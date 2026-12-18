using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NMTools.Core;
using NMTools.Core.Updates;

namespace NMTools.App.Services;

public sealed record DiagnosticPackageRequest(
    string LogsDirectory,
    string DataDirectory,
    string OutputPath,
    Version AppVersion,
    InputBridgeOptions Options,
    DateTimeOffset? GeneratedAt = null);

public sealed record DiagnosticPackageResult(
    string OutputPath,
    IReadOnlyList<string> Entries,
    long SizeBytes);

/// <summary>
/// 生成可单独打开发送的诊断包：
/// 最近 3 天诊断日志、NMTools-updater.log、last-error.txt 和白名单设置摘要。
/// 不读取设置文件原文、输入正文、剪贴板内容、窗口标题或远程主机信息。
/// </summary>
public static class DiagnosticPackageBuilder
{
    public const string SummaryEntryName = "summary.json";
    public const string LastErrorEntryName = "last-error.txt";
    private const string LogsEntryPrefix = "logs/";
    private const int RecentLogDays = 3;

    public static DiagnosticPackageResult Build(DiagnosticPackageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.LogsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OutputPath);
        ArgumentNullException.ThrowIfNull(request.AppVersion);
        ArgumentNullException.ThrowIfNull(request.Options);

        var outputPath = Path.GetFullPath(request.OutputPath);
        var outputDirectory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        var tempPath = outputPath + ".tmp-" + Guid.NewGuid().ToString("N");
        var entries = new List<string>();
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var (entryName, bytes) in CollectFiles(request))
                {
                    AddEntry(archive, entryName, bytes);
                    entries.Add(entryName);
                }

                var summaryBytes = Encoding.UTF8.GetBytes(BuildSummaryJson(request));
                AddEntry(archive, SummaryEntryName, summaryBytes);
                entries.Add(SummaryEntryName);
            }

            File.Move(tempPath, outputPath, overwrite: true);
            return new DiagnosticPackageResult(
                outputPath,
                entries,
                new FileInfo(outputPath).Length);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // 清理本次创建的临时文件失败不掩盖原始异常。
            }

            throw;
        }
    }

    private static IEnumerable<(string EntryName, byte[] Bytes)> CollectFiles(
        DiagnosticPackageRequest request)
    {
        var today = DateOnly.FromDateTime((request.GeneratedAt ?? DateTimeOffset.Now).DateTime);
        var oldest = today.AddDays(-(RecentLogDays - 1));

        if (Directory.Exists(request.LogsDirectory))
        {
            var logFiles = new List<(string Name, string Path)>();
            foreach (var path in Directory.EnumerateFiles(request.LogsDirectory, "NMTools-*.log"))
            {
                var fileName = Path.GetFileName(path);
                if (string.Equals(
                        fileName,
                        PortableLayout.UpdaterLogFileName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    logFiles.Add((fileName, path));
                    continue;
                }

                if (TryParseLogDate(fileName, out var fileDate)
                    && fileDate >= oldest
                    && fileDate <= today)
                {
                    logFiles.Add((fileName, path));
                }
            }

            foreach (var (name, path) in logFiles
                         .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                byte[] bytes;
                try
                {
                    bytes = ReadAllBytesShared(path);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                yield return (LogsEntryPrefix + name, bytes);
            }
        }

        var lastErrorPath = Path.Combine(
            request.DataDirectory,
            NMTools.App.Infrastructure.LastErrorReport.FileName);
        if (File.Exists(lastErrorPath))
        {
            byte[]? bytes = null;
            try
            {
                bytes = ReadAllBytesShared(lastErrorPath);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
            }

            if (bytes is not null)
            {
                yield return (LastErrorEntryName, bytes);
            }
        }
    }

    private static bool TryParseLogDate(string fileName, out DateOnly date)
    {
        date = default;
        if (!fileName.StartsWith("NMTools-", StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stamp = fileName["NMTools-".Length..^".log".Length];
        return stamp.Length == 8
            && DateOnly.TryParseExact(
                stamp,
                "yyyyMMdd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out date);
    }

    private static string BuildSummaryJson(DiagnosticPackageRequest request)
    {
        var options = request.Options;
        var summary = new
        {
            generatedAt = (request.GeneratedAt ?? DateTimeOffset.Now).ToString("O"),
            appVersion = request.AppVersion.ToString(),
            updateChannel = options.UpdateChannel.ToString(),
            osVersion = Environment.OSVersion.VersionString,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            is64BitProcess = Environment.Is64BitProcess,
            settings = new
            {
                schemaVersion = SettingsSchema.CurrentVersion,
                hotkeyModifiers = options.HotkeyModifiers.ToString(),
                hotkeyVirtualKey = $"0x{options.HotkeyVirtualKey:X2}",
                retryHotkeyModifiers = options.RetryHotkeyModifiers.ToString(),
                retryHotkeyVirtualKey = $"0x{options.RetryHotkeyVirtualKey:X2}",
                clipboardSettleDelayMs = (int)Math.Round(
                    options.PostActivationClipboardSettleDelay.TotalMilliseconds),
                enableVisualEffects = options.EnableVisualEffects,
                checkUpdatesOnStartup = options.CheckUpdatesOnStartup,
                updateChannel = options.UpdateChannel.ToString(),
                maxInputLength = options.MaxInputLength,
                pasteBindings = options.PasteBindings,
            },
        };

        return JsonSerializer.Serialize(
            summary,
            new JsonSerializerOptions { WriteIndented = true });
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string entryName, byte[] bytes)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }
}

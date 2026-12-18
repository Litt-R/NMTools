using System.IO;

namespace NMTools.App.Infrastructure;

/// <summary>
/// 把未处理异常写入 program/data/last-error.txt。写失败时静默返回 false，
/// 异常处理器本身绝不能因为诊断写入失败而再次抛出异常。
/// </summary>
public static class LastErrorReport
{
    public const string FileName = "last-error.txt";

    public static bool TryWrite(
        string dataDirectory,
        string source,
        Exception? exception,
        object? exceptionObject = null)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var path = Path.Combine(dataDirectory, FileName);
            var typeName = exception?.GetType().Name
                ?? exceptionObject?.GetType().Name
                ?? "unknown";
            var detail = exception?.ToString()
                ?? exceptionObject?.ToString()
                ?? "(no exception object)";
            File.WriteAllText(
                path,
                $"{DateTimeOffset.Now:O}\nsource={source}\ntype={typeName}\n{detail}\n");
            return true;
        }
        catch
        {
            return false;
        }
    }
}

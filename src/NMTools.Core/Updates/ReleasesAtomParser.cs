using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace NMTools.Core.Updates;

/// <summary>
/// 从 <c>releases.atom</c> 中按 tag 查找更新说明（见 ADR 0006）。
///
/// 两条硬性规则：
/// - **tag 只从 <c>&lt;link rel="alternate" href=".../releases/tag/{tag}"&gt;</c> 取，不取 <c>&lt;title&gt;</c>**。
///   <c>&lt;title&gt;</c> 是可在 GitHub 后台随意改写的 release 显示名（例如 "NMTools v0.7.0"），
///   只有链接里的才是真正的 tag。
/// - **不负责判断"哪个是最新版"**。Atom 包含预发布和草稿，用它挑最新版会把预发布当成稳定版推给用户；
///   最新版由 <c>releases/latest</c> 的 302 语义决定。
/// </summary>
public static class ReleasesAtomParser
{
    private static readonly XNamespace AtomNamespace = "http://www.w3.org/2005/Atom";

    /// <summary>
    /// 查找 tag 对应的更新说明，返回**已截断**的纯文本，供界面展示。
    /// entry 不存在或结构异常时返回空字符串。
    /// </summary>
    public static string FindNotes(string? atomXml, string? tagName)
    {
        var text = FindFullNotes(atomXml, tagName);
        return text.Length > UpdateManifest.MaxNotesLength
            ? text[..UpdateManifest.MaxNotesLength]
            : text;
    }

    /// <summary>
    /// 同 <see cref="FindNotes"/>，但不截断。
    ///
    /// 摘要必须从完整文本里提取：64 位哈希正好落在截断处时，用截断后的文本会找不到它，
    /// 导致"发布了带哈希的说明却校验不上"。
    /// </summary>
    public static string FindFullNotes(string? atomXml, string? tagName)
    {
        if (string.IsNullOrWhiteSpace(atomXml) || string.IsNullOrWhiteSpace(tagName))
        {
            return string.Empty;
        }

        var entry = FindEntry(atomXml, tagName);
        if (entry is null)
        {
            return string.Empty;
        }

        // content 是 HTML（<h1>、<li> 等），降级成纯文本再交给界面。
        var content = entry.Element(AtomNamespace + "content")?.Value
            ?? entry.Element(AtomNamespace + "summary")?.Value
            ?? string.Empty;

        return HtmlText.ToPlainText(content);
    }

    /// <summary>
    /// 从整份 Atom 源中找出最新一条可解析为数字版本的 tag，供测试版渠道使用。
    ///
    /// 为什么测试版可以这样做而稳定版不行：Atom 包含预发布，稳定版必须依赖
    /// <c>releases/latest</c> 的 302 语义（ADR 0006）；测试版渠道本来就接受预发布，
    /// 只需要按 <c>&lt;updated&gt;</c> 找最新一条。非数字 tag（nightly、-beta 后缀）
    /// 一律跳过，因此测试版的 GitHub tag 必须使用纯数字版本号，预发布标记放在
    /// release 属性上而不是 tag 后缀里。
    /// </summary>
    public static string? FindLatestTag(string? atomXml)
    {
        var candidates = FindCandidateTags(atomXml);
        return candidates.Count == 0 ? null : candidates[0];
    }

    /// <summary>
    /// 按更新时间从新到旧返回 Atom 中所有可解析为稳定版本的 tag。
    ///
    /// 测试版渠道需要逐个确认候选 tag 是否真的有对应的 Release 资产：GitHub 的
    /// <c>releases.atom</c> 可能包含只有 tag、尚未创建 Release 的条目（例如测试构建
    /// 推送了 tag 但还没上传安装包）。保留候选列表，供调用方跳过不可下载的候选。
    /// 没有 <c>updated</c> 的 entry 按文档顺序排在已有时间戳的 entry 之后。
    /// </summary>
    public static IReadOnlyList<string> FindCandidateTags(string? atomXml)
    {
        if (string.IsNullOrWhiteSpace(atomXml))
        {
            return [];
        }

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreWhitespace = false,
            };

            using var reader = XmlReader.Create(new System.IO.StringReader(atomXml), settings);
            var document = XDocument.Load(reader, LoadOptions.None);
            var feed = document.Root;
            if (feed is null || feed.Name != AtomNamespace + "feed")
            {
                return [];
            }

            var candidates = new List<(string Tag, DateTimeOffset Timestamp, int Order)>();
            var order = 0;
            foreach (var entry in feed.Elements(AtomNamespace + "entry"))
            {
                var tag = GetEntryTag(entry);
                if (tag is null || !ReleaseVersion.TryParseStableTag(tag, out _))
                {
                    continue;
                }

                candidates.Add((tag, ReadTimestamp(entry), order++));
            }

            return candidates
                .OrderByDescending(candidate => candidate.Timestamp)
                .ThenBy(candidate => candidate.Order)
                .Select(candidate => candidate.Tag)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (XmlException)
        {
            return [];
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }

    private static DateTimeOffset ReadTimestamp(XElement entry)
    {
        var text = (string?)entry.Element(AtomNamespace + "updated")
            ?? (string?)entry.Element(AtomNamespace + "published");
        if (DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var timestamp))
        {
            return timestamp;
        }

        return DateTimeOffset.MinValue;
    }

    private static string? GetEntryTag(XElement entry)
    {
        foreach (var link in entry.Elements(AtomNamespace + "link"))
        {
            if (!string.Equals(
                    (string?)link.Attribute("rel"),
                    "alternate",
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var tag = UpdateSource.TryExtractTagFromReleaseUrl((string?)link.Attribute("href"));
            if (tag is not null)
            {
                return tag;
            }
        }

        return null;
    }

    /// <summary>
    /// 按 tag 精确匹配 entry。匹配依据是 alternate 链接的末段，大小写不敏感
    /// （GitHub 的 tag 大小写不敏感）。
    /// </summary>
    internal static XElement? FindEntry(string atomXml, string tagName)
    {
        try
        {
            // 禁用 DTD 和外部实体解析：来源是外部文档，不能让它触发网络或本地文件读取。
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreWhitespace = false,
            };

            using var reader = XmlReader.Create(new System.IO.StringReader(atomXml), settings);
            var document = XDocument.Load(reader, LoadOptions.None);
            var feed = document.Root;
            if (feed is null || feed.Name != AtomNamespace + "feed")
            {
                return null;
            }

            foreach (var entry in feed.Elements(AtomNamespace + "entry"))
            {
                if (MatchesTag(entry, tagName))
                {
                    return entry;
                }
            }

            return null;
        }
        catch (XmlException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool MatchesTag(XElement entry, string tagName)
    {
        foreach (var link in entry.Elements(AtomNamespace + "link"))
        {
            if (!string.Equals(
                    (string?)link.Attribute("rel"),
                    "alternate",
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var href = (string?)link.Attribute("href");
            var extracted = UpdateSource.TryExtractTagFromReleaseUrl(href);
            if (extracted is not null
                && string.Equals(extracted, tagName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

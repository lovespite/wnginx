using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace Wnginx;

internal sealed record Notice(bool Enabled, string Title, string Html,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PublicationId = null);

internal sealed class NoticeStore(string directory)
{
    public NoticeFile Fixed { get; } = new(Path.Join(directory, "notice.json"), popup: false);
    public NoticeFile Popup { get; } = new(Path.Join(directory, "notice-popup.json"), popup: true);
}

internal sealed class NoticeFile(string path, bool popup)
{
    private static readonly Notice Hidden = new(false, "通知", "");
    private readonly Lock _gate = new();
    private volatile Notice _current = Load(path, popup);

    public Notice Current => _current;

    public Notice Save(Notice input)
    {
        var clean = Sanitize(input);
        // Only a publish action creates an ID. Editing a draft or restarting cannot
        // reset acknowledgements, and the client cannot reuse an earlier ID.
        if (popup && clean.Enabled) clean = clean with { PublicationId = Guid.NewGuid() };
        lock (_gate)
        {
            Files.Save(path, AppJson.Default.Notice, clean);
            _current = clean;
            return clean;
        }
    }

    private static Notice Load(string path, bool popup)
    {
        try
        {
            // Even fully JSON-escaped content is smaller than this bound.
            if (new FileInfo(path) is { Exists: true, Length: > 256 * 1024 })
                throw new InvalidDataException();
            var saved = Files.Load(path, AppJson.Default.Notice, Hidden);
            var clean = Sanitize(saved);
            if (!popup || !clean.Enabled) return clean;
            if (saved.PublicationId is not { } id || id == Guid.Empty) throw new InvalidDataException();
            return clean with { PublicationId = id };
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException
            or IOException or UnauthorizedAccessException)
        {
            // Keep a corrupt file for recovery; never serve its unvalidated contents.
            Console.Error.WriteLine($"无法读取通知配置，已隐藏通知。请检查 {Path.GetFileName(path)} 或在管理面板中重新保存。");
            return Hidden;
        }
    }

    private static Notice Sanitize(Notice input)
    {
        if (input.Title is null or { Length: > 80 } || input.Title.Any(char.IsControl))
            throw new ArgumentException("通知标题最多 80 个字符，不能有换行或控制字符。");
        if (input.Html is null or { Length: > 24000 })
            throw new ArgumentException("通知正文（含格式）最多 24000 个字符。");

        // The editor emits balanced HTML. Normalize its void element and named
        // space, then rebuild the fragment rather than copying source markup.
        var source = input.Html.Replace("<br>", "<br/>", StringComparison.OrdinalIgnoreCase)
            .Replace("&nbsp;", "&#160;", StringComparison.Ordinal);
        var output = new StringBuilder();
        bool hasText = false;
        try
        {
            using var reader = XmlReader.Create(new StringReader(source), new XmlReaderSettings
            {
                ConformanceLevel = ConformanceLevel.Fragment,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            while (reader.Read())
            {
                if (reader.Depth > 48) throw new ArgumentException("通知正文格式嵌套过深。");
                switch (reader.NodeType)
                {
                    case XmlNodeType.Text or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                        hasText |= reader.Value.Any(c => !char.IsWhiteSpace(c) &&
                            char.GetUnicodeCategory(c) != UnicodeCategory.Format);
                        output.Append(WebUtility.HtmlEncode(reader.Value));
                        break;
                    case XmlNodeType.Element:
                        var tag = reader.Name.ToLowerInvariant();
                        if (tag == "a")
                        {
                            if (reader.AttributeCount != 1 || reader.GetAttribute("href") is not { } href ||
                                !Uri.TryCreate(href, UriKind.Absolute, out var uri) ||
                                uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
                                uri.UserInfo.Length != 0 || !uri.IsWellFormedOriginalString())
                                throw new ArgumentException("通知链接需要完整的 http:// 或 https:// 地址，且不能包含凭证。");
                            output.Append("<a href=\"").Append(WebUtility.HtmlEncode(uri.AbsoluteUri)).Append("\">");
                        }
                        else
                        {
                            if (reader.HasAttributes || tag is not ("p" or "div" or "br" or "b" or "strong"
                                or "i" or "em" or "u" or "s" or "strike" or "ul" or "ol" or "li" or "h3"
                                or "blockquote") || (tag == "br" && !reader.IsEmptyElement))
                                throw new ArgumentException("通知正文包含不支持的标签或属性。");
                            output.Append('<').Append(tag).Append('>');
                        }
                        if (reader.IsEmptyElement && tag != "br")
                            output.Append("</").Append(tag).Append('>');
                        break;
                    case XmlNodeType.EndElement:
                        // XmlReader only returns an end tag matching an approved start tag.
                        output.Append("</").Append(reader.Name.ToLowerInvariant()).Append('>');
                        break;
                    default:
                        throw new ArgumentException("通知正文包含不支持的内容。");
                }
            }
        }
        catch (XmlException ex)
        {
            throw new ArgumentException("通知正文格式无效，请清除格式后重试。", ex);
        }
        if (output.Length > 24000)
            throw new ArgumentException("通知正文（含格式）最多 24000 个字符。");
        if (input.Enabled && !hasText)
            throw new ArgumentException("发布之前请填写通知正文。");
        var title = string.IsNullOrWhiteSpace(input.Title) ? Hidden.Title : input.Title.Trim();
        return new Notice(input.Enabled, title, output.ToString());
    }
}

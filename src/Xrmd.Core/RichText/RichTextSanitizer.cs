using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Ganss.Xss;
using Xrmd.Model.Metadata;

namespace Xrmd.Core.RichText;

/// <summary>
/// The allow-list applied to every write of a RichText memo column (design 2026-12-22): sanitizing removes, never rejects. An
/// element that is not allowed is replaced by its content, except those of <see cref="DroppedWithContent"/>.
/// </summary>
public static class RichTextSanitizer
{
    /// <summary>Elements whose content is code, resources or fallback markup rather than text of the message.</summary>
    private static readonly HashSet<string> DroppedWithContent = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "meta", "link", "title", "template", "noscript", "iframe", "frame", "frameset", "noframes", "object",
        "embed", "noembed", "applet", "svg", "math", "xmp", "plaintext",
    };

    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "br", "b", "strong", "i", "em", "u", "s", "span", "div", "ul", "ol", "li", "blockquote", "pre", "code",
        "h1", "h2", "h3", "h4", "h5", "h6", "table", "thead", "tbody", "tr", "td", "th", "hr", "a", "img", "font", "center",
    };

    /// <summary>
    /// "&lt;ada@x.test&gt;": an address, not a tag. The charset is strict (no slash, equals sign, quote or whitespace), so that no
    /// attribute can hide in it. Valid in .NET and JavaScript, like <see cref="TagStartPattern"/>.
    /// </summary>
    public const string AddressPattern = @"<[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+>";

    /// <summary>
    /// The start of a start or end tag. Whatever follows the first letter: a browser makes an element of any name and runs its
    /// handlers, so no list of names or of following characters is complete.
    /// </summary>
    public const string TagStartPattern = @"<\/?[a-zA-Z]";

    private static readonly Regex Addresses = new(AddressPattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex HtmlMarkup = new(
        "<!|" + TagStartPattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HtmlSanitizer Sanitizer = Create();

    public static bool IsRichText(ColumnDefinition column) =>
        column is MemoColumn { Format: TextDisplayFormat.RichText } or MemoColumn { FormatName.Value: "RichText" };

    /// <summary>
    /// Whether <paramref name="value"/> is HTML: once addresses (<see cref="AddressPattern"/>) are set aside, it holds a comment, a declaration or
    /// the start of a tag. "Ada &lt;ada@x.test&gt;" and "a &lt; b" are text.
    /// </summary>
    public static bool IsHtml(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return HtmlMarkup.IsMatch(Addresses.Replace(value, ""));
    }

    /// <summary><paramref name="html"/> without what is not allowed; a value that is not HTML (<see cref="IsHtml"/>) is returned as given.</summary>
    public static string Sanitize(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        // Plain text is not parsed nor re-encoded (line breaks, '&', '<' and '>' stay as written).
        return IsHtml(html) ? Sanitizer.Sanitize(html) : html;
    }

    private static HtmlSanitizer Create()
    {
        var sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
        {
            AllowedTags = AllowedTags,
            AllowedAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "href", "src", "alt", "width", "height", "style",
                // The layout of received email (tables and <font>).
                "colspan", "rowspan", "align", "valign", "bgcolor", "cellpadding", "cellspacing", "border", "color", "face", "size",
            },
            UriAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "href", "src" },
            // "data" is not a scheme of the list: FilterUrl lets it through for an image source only.
            AllowedSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "http", "https", "mailto", "tel", "cid" },
            AllowedCssProperties = new HashSet<string>(HtmlSanitizerDefaults.AllowedCssProperties.Where(IsAllowedCss),
                StringComparer.OrdinalIgnoreCase),
        })
        {
            KeepChildNodes = true,
        };
        sanitizer.AllowDataAttributes = false;
        sanitizer.RemovingTag += (_, e) =>
        {
            if (!DroppedWithContent.Contains(e.Tag.LocalName)) return;
            while (e.Tag.FirstChild is { } child) e.Tag.RemoveChild(child);
        };
        sanitizer.FilterUrl += (_, e) =>
        {
            if (e.Tag.LocalName == "img" && e.OriginalUrl == e.Tag.GetAttribute("src")
                && e.OriginalUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                e.SanitizedUrl = e.OriginalUrl;
        };
        return sanitizer;
    }

    private static bool IsAllowedCss(string property) =>
        property is "color" or "background-color" or "width" or "height" or "font"
            // The layout of received email; nothing that places content outside its box (position, z-index, float).
            or "display" or "background" or "line-height" or "vertical-align" or "max-width" or "min-width" or "max-height"
            or "white-space" or "list-style-type" or "table-layout" or "overflow" or "visibility"
        || property.StartsWith("font-", StringComparison.Ordinal) || property.StartsWith("text-", StringComparison.Ordinal)
        || property.StartsWith("margin", StringComparison.Ordinal) || property.StartsWith("padding", StringComparison.Ordinal)
        || property.StartsWith("border", StringComparison.Ordinal);
}

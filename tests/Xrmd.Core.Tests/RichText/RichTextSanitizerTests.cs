using AngleSharp.Html.Parser;
using FluentAssertions;
using Xrmd.Core.RichText;
using Xrmd.Model.Metadata;

namespace Xrmd.Core.Tests.RichText;

public sealed class RichTextSanitizerTests
{
    private static string Text(string html) => new HtmlParser().ParseDocument(html).Body!.TextContent;

    [Theory]
    [InlineData("<script>alert(1)</script>", "<script", "alert")]
    [InlineData("<img src=\"cid:a@b\" onerror=\"alert(1)\">", "onerror", "alert")]
    [InlineData("<a href=\"javascript:alert(1)\">link</a>", "javascript", "alert")]
    [InlineData("<a href=\"  JaVaScRiPt:alert(1)\">link</a>", "script:", "alert")]
    [InlineData("<iframe src=\"https://x.test\">inner</iframe>", "<iframe", "inner")]
    [InlineData("<object data=\"x.swf\">inner</object>", "<object", "inner")]
    [InlineData("<embed src=\"x.swf\">", "<embed", "x.swf")]
    [InlineData("<meta http-equiv=\"refresh\" content=\"0;url=https://x.test\">", "<meta", "x.test")]
    [InlineData("<link rel=\"stylesheet\" href=\"https://x.test/a.css\">", "<link", "x.test")]
    [InlineData("<style>body{display:none}</style>", "<style", "display")]
    [InlineData("<svg><style>.a{}</style><script>alert(1)</script></svg>", "<svg", "alert")]
    public void Sanitize_RemovesScriptsAndHandlers(string bad, string tag, string content)
    {
        var result = RichTextSanitizer.Sanitize($"<p>before</p>{bad}<p>after</p>");

        result.Should().NotContainEquivalentOf(tag).And.NotContain(content);
        result.Should().Contain("<p>before</p>").And.Contain("<p>after</p>");
    }

    [Theory]
    [InlineData("<form action=\"https://x.test\"><input name=\"p\">kept text</form>")]
    [InlineData("<body><article><section>kept text</section></article></body>")]
    [InlineData("<html><head><title>no</title></head><body><nav>kept text</nav></body></html>")]
    public void Sanitize_UnwrapsOtherElements_KeepingText(string html)
    {
        var result = RichTextSanitizer.Sanitize(html);

        Text(result).Should().Be("kept text");
        result.Should().Be("kept text");
    }

    [Fact]
    public void Sanitize_KeepsFormatting()
    {
        const string html = "<p>a<br><b>b</b><strong>s</strong><i>i</i><em>e</em><u>u</u><s>s</s><span>sp</span></p>" +
            "<div><ul><li>1</li></ul><ol><li>2</li></ol><blockquote>q</blockquote><pre>p</pre><code>c</code></div>" +
            "<h1>1</h1><h2>2</h2><h3>3</h3><h4>4</h4><h5>5</h5><h6>6</h6>" +
            "<table><thead><tr><th>h</th></tr></thead><tbody><tr><td>d</td></tr></tbody></table><hr>" +
            "<a href=\"https://x.test/\">w</a><a href=\"mailto:a@x.test\">m</a><a href=\"tel:+39123\">t</a>" +
            "<img src=\"https://x.test/a.png\" alt=\"A\" width=\"10\" height=\"20\">";

        RichTextSanitizer.Sanitize(html).Should().Be(html);
    }

    [Fact]
    public void Sanitize_KeepsTheLayoutCssOfReceivedEmail()
    {
        var preheader = RichTextSanitizer.Sanitize("<div style=\"display:none;max-height:0;overflow:hidden\">preview</div>");

        preheader.Should().Contain("display: none").And.Contain("max-height: 0").And.Contain("overflow: hidden");
        RichTextSanitizer.Sanitize("<p style=\"background:#ff0000\">x</p>").Should().MatchRegex("background[^\"]*(#ff0000|rgba?\\(255, 0, 0)");
    }

    [Fact]
    public void Sanitize_RemovesScriptUrlsFromBackground_AndPositioning()
    {
        var result = RichTextSanitizer.Sanitize(
            "<p style=\"background:url(javascript:alert(1));position:fixed;z-index:9;float:left\">x</p>");

        result.Should().NotContain("javascript").And.NotContain("position: fixed").And.NotContain("z-index").And.NotContain("float");
    }

    [Theory]
    [InlineData("color")]
    [InlineData("background-color")]
    [InlineData("font-family")]
    [InlineData("font-size")]
    [InlineData("font-weight")]
    [InlineData("font-style")]
    [InlineData("text-align")]
    [InlineData("text-decoration")]
    [InlineData("text-indent")]
    [InlineData("margin")]
    [InlineData("margin-left")]
    [InlineData("padding")]
    [InlineData("padding-top")]
    [InlineData("border")]
    [InlineData("border-bottom")]
    [InlineData("border-collapse")]
    [InlineData("width")]
    [InlineData("height")]
    public void Sanitize_KeepsStyle(string property)
    {
        var value = property switch
        {
            "color" or "background-color" => "red",
            "font-family" => "Arial",
            "font-weight" => "bold",
            "font-style" => "italic",
            "text-align" => "center",
            "text-decoration" => "underline",
            "border" or "border-bottom" => "1px solid red",
            "border-collapse" => "collapse",
            _ => "10px",
        };

        var result = RichTextSanitizer.Sanitize($"<p style=\"{property}: {value}; position: fixed; float: left\">x</p>");

        var style = new HtmlParser().ParseDocument(result).QuerySelector("p")!.GetAttribute("style")!;
        var names = style.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Split(':')[0].Trim()).ToList();
        // A shorthand may be written back as its longhands ("margin" as "margin-top"...), a longhand only as itself.
        if (property is "margin" or "padding" or "border" or "border-bottom" or "text-decoration")
            names.Should().Contain(n => n == property || n.StartsWith(property + "-", StringComparison.Ordinal));
        else
            names.Should().Contain(property);
        names.Should().NotContain("position").And.NotContain("float");
    }

    [Theory]
    [InlineData("position: fixed")]
    [InlineData("float: left")]
    [InlineData("content: 'x'")]
    [InlineData("z-index: 9999")]
    [InlineData("behavior: url(x.htc)")]
    [InlineData("background-image: url(https://x.test/a.png)")]
    [InlineData("border-image: url(javascript:alert(1)) 30 stretch")]
    [InlineData("width: expression(alert(1))")]
    public void Sanitize_RemovesOtherStyle(string style)
    {
        var result = RichTextSanitizer.Sanitize($"<p style=\"{style}\">x</p>");

        result.Should().NotContain("position").And.NotContain("float").And.NotContain("content").And.NotContain("z-index")
            .And.NotContain("behavior").And.NotContain("url(").And.NotContain("alert").And.Contain(">x</p>");
    }

    [Theory]
    [InlineData("<img src=\"cid:img1@x\">")]
    [InlineData("<img src=\"data:image/png;base64,iVBORw0KGgo=\">")]
    public void Sanitize_KeepsCidAndDataImages(string html) => RichTextSanitizer.Sanitize(html).Should().Be(html);

    [Theory]
    [InlineData("<img src=\"data:text/html,<b>x</b>\">")]
    [InlineData("<a href=\"data:image/png;base64,iVBORw0KGgo=\">x</a>")]
    [InlineData("<a href=\"data:text/html,x\">x</a>")]
    public void Sanitize_RemovesOtherDataUrls(string html) => RichTextSanitizer.Sanitize(html).Should().NotContain("data:");

    [Fact]
    public void Sanitize_KeepsEntitiesAndUnicode()
    {
        const string html = "<p>&#232; è &nbsp;x 😀 &lt;b&gt; &amp;amp;</p>";

        var result = RichTextSanitizer.Sanitize(html);

        Text(result).Should().Be(Text(html)).And.Be("è è \u00a0x 😀 <b> &amp;");
        RichTextSanitizer.Sanitize(result).Should().Be(result);
    }

    [Theory]
    [InlineData("line1\nline2")]
    [InlineData("line1\r\n  line2 > a & b \"q\" &nbsp; è 😀")]
    [InlineData("")]
    public void Sanitize_PlainText_Unchanged(string text) => RichTextSanitizer.Sanitize(text).Should().Be(text);

    [Fact]
    public void Sanitize_KeepsEmailTableLayout()
    {
        const string html = "<center><table width=\"600\" height=\"10\" border=\"0\" cellpadding=\"4\" cellspacing=\"0\" bgcolor=\"#ffffff\" align=\"center\">" +
            "<tbody><tr valign=\"top\"><td colspan=\"2\" rowspan=\"3\" align=\"right\" bgcolor=\"red\">x</td></tr></tbody></table></center>";

        RichTextSanitizer.Sanitize(html).Should().Be(html);
    }

    [Theory]
    [InlineData("<font color=\"red\">x</font>")]
    [InlineData("<font color=\"#333333\" face=\"Arial\" size=\"2\">x</font>")]
    public void Sanitize_KeepsFont(string html) => RichTextSanitizer.Sanitize(html).Should().Be(html);

    [Theory]
    [InlineData("Ada <ada@x.test>")]
    [InlineData("a < b\nc")]
    [InlineData("x </ p> <1> <a@x.test>")]
    [InlineData("x </ p> <1>")]
    public void Sanitize_TextThatIsNotHtml_Unchanged(string text)
    {
        RichTextSanitizer.IsHtml(text).Should().BeFalse();
        RichTextSanitizer.Sanitize(text).Should().Be(text);
    }

    [Theory]
    [InlineData("<p>x</p>")]
    [InlineData("x</DIV >")]
    [InlineData("a<br/>b")]
    [InlineData("<IMG\nsrc=x>")]
    [InlineData("<!-- c -->")]
    [InlineData("<!DOCTYPE html>")]
    [InlineData("<button>x</button>")]
    [InlineData("<b")]
    [InlineData("<http://x>")]
    [InlineData("see <https://a.b/c?d=1>")]
    public void IsHtml_TagsAndDeclarations(string value) => RichTextSanitizer.IsHtml(value).Should().BeTrue();

    [Theory]
    [InlineData("<video src=x onerror=alert(1)>")]
    [InlineData("<audio src=x onerror=alert(1)>")]
    [InlineData("<image src=x onerror=alert(1)>")]
    [InlineData("<details open ontoggle=alert(1)>")]
    [InlineData("<marquee onstart=alert(1)>")]
    public void Sanitize_AnyTag_IsSanitized(string payload)
    {
        RichTextSanitizer.IsHtml(payload).Should().BeTrue();

        var result = RichTextSanitizer.Sanitize(payload);

        result.Should().NotContain("onerror").And.NotContain("ontoggle").And.NotContain("alert");
        new HtmlParser().ParseDocument(result).QuerySelector("video, audio, marquee, details").Should().BeNull();
    }

    [Theory]
    [InlineData("<img//src=x onerror=alert(1)>")]
    [InlineData("<x$ onmouseover=alert(1)>")]
    [InlineData("<https://x onclick=1>")]
    [InlineData("<ada@x.test onclick=1>")]
    [InlineData("<a:/onmouseover=alert(1)>")]
    [InlineData("<img/src=x/onerror=alert(1)//@a>")]
    [InlineData("<iframe/srcdoc=&lt;script&gt;alert(1)&lt;/script&gt;@a>")]
    [InlineData("<http:/onmouseover=alert(1)>")]
    public void Sanitize_UnusualTagSyntax_LosesHandlers(string payload)
    {
        RichTextSanitizer.IsHtml(payload).Should().BeTrue();

        var result = RichTextSanitizer.Sanitize(payload);

        var document = new HtmlParser().ParseDocument(result);
        document.All.SelectMany(e => e.Attributes).Should().NotContain(a => a.Name.StartsWith("on", StringComparison.Ordinal));
        document.QuerySelector("iframe").Should().BeNull();
    }

    [Fact]
    public void Sanitize_CustomElement_IsUnwrapped() =>
        RichTextSanitizer.Sanitize("<x-foo onclick=1>t</x-foo>").Should().Be("t");

    [Theory]
    [InlineData("<o:p onclick=1>x</o:p>", "x")]
    [InlineData("<x_y onclick=1>t</x_y>", "t")]
    [InlineData("<a.b onclick=1>t</a.b>", "t")]
    public void Sanitize_TagNameWithPunctuation_IsUnwrapped(string value, string expected) =>
        RichTextSanitizer.Sanitize(value).Should().Be(expected);

    [Fact]
    public void Sanitize_ScriptInText_IsSanitized() =>
        RichTextSanitizer.Sanitize("hi <script>alert(1)</script>").Should().Be("hi ");

    [Fact]
    public void Sanitize_DeeplyNestedHtml_DoesNotOverflow()
    {
        var html = string.Concat(Enumerable.Repeat("<div>", 100_000)) + "x";

        Text(RichTextSanitizer.Sanitize(html)).Should().Be("x");
    }

    [Fact]
    public void IsRichText_ByFormatOrFormatName()
    {
        RichTextSanitizer.IsRichText(new MemoColumn { Format = TextDisplayFormat.RichText }).Should().BeTrue();
        RichTextSanitizer.IsRichText(new MemoColumn { FormatName = new MemoFormatId { Value = "RichText" } }).Should().BeTrue();
        RichTextSanitizer.IsRichText(new MemoColumn { Format = TextDisplayFormat.TextArea }).Should().BeFalse();
        RichTextSanitizer.IsRichText(new MemoColumn()).Should().BeFalse();
    }
}

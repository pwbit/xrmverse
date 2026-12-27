using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Core.Errors;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Solution.Tests.SourceLayout;

public partial class UnpackTests
{
    [Theory]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a\tb")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("CON")]
    [InlineData("prn")]
    [InlineData("Aux")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData("com9")]
    [InlineData("LPT1")]
    [InlineData("lpt9.txt")]
    [InlineData("nul.tar.gz")]
    public void Names_that_cannot_be_written_everywhere_are_refused(string name)
    {
        var act = () => UnpackRules.SafeSegment(name, "table");
        act.Should().Throw<XrmdFaultException>().Which.HttpStatus.Should().Be(400);
    }

    [Theory]
    [InlineData("demo_Project")]
    [InlineData("{a07738a0-2593-486c-a9d7-3ef1ec96515f}")]
    [InlineData("CONSOLE")]
    [InlineData("COM10")]
    [InlineData("a.b")]
    public void Ordinary_names_are_accepted(string name) => UnpackRules.SafeSegment(name, "table").Should().Be(name);
}

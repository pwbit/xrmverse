using System.Text;
using FluentAssertions;

namespace Xrmd.Solution.Tests;

/// <summary>The secret scanner (X.17b, moved to the solution source library by X.17c): rules, encodings and findings that never hold the value.</summary>
public sealed class GitSecretScannerTests
{
    private static byte[] B(string text) => Encoding.UTF8.GetBytes(text);

    private static IReadOnlyList<GitSecretFinding> Scan(string text, string path = "src/Acme/WebResources/x.js") =>
        GitSecretScanner.Scan(new Dictionary<string, byte[]> { [path] = B(text) });

    [Theory]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIE\n-----END RSA PRIVATE KEY-----", GitSecretRules.PrivateKey)]
    [InlineData("-----BEGIN PRIVATE KEY-----", GitSecretRules.PrivateKey)]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----", GitSecretRules.PrivateKey)]
    [InlineData("const t = 'ghp_abcdefghijklmnopqrstuvwxyz0123456789';", GitSecretRules.GitHubToken)]
    [InlineData("github_pat_11ABCDEFG0abcdefghijkl_mnopqrstuvwxyz0123456789", GitSecretRules.GitHubToken)]
    [InlineData("token: gho_abcdefghijklmnopqrstuvwxyz0123456789", GitSecretRules.GitHubToken)]
    [InlineData("token: ghs_abcdefghijklmnopqrstuvwxyz0123456789", GitSecretRules.GitHubToken)]
    [InlineData("glpat-abcdefghij0123456789", GitSecretRules.GitLabToken)]
    [InlineData("key = AKIAIOSFODNN7EXAMPLE", GitSecretRules.AwsAccessKey)]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=a;AccountKey=abcdefghijklmnopqrstuvwxyz0123456789==;", GitSecretRules.AzureStorageKey)]
    [InlineData("?SharedAccessSignature=sv=2020-08-04&sr=b&sig=abcdefghij", GitSecretRules.SharedAccessSignature)]
    [InlineData("Server=db;Database=x;User Id=sa;Password=Sup3rS3cret!;", GitSecretRules.ConnectionStringPassword)]
    [InlineData("Server=db;Database=x;Uid=sa;Pwd=Sup3rS3cret!", GitSecretRules.ConnectionStringPassword)]
    [InlineData("Server=db;Database=x;User Id=sa;Password = Sup3rS3cret!;", GitSecretRules.ConnectionStringPassword)]
    [InlineData("Server=db; Uid=sa; Pwd =x", GitSecretRules.ConnectionStringPassword)]
    [InlineData("Host=db;Username=sa;PASSWORD=Sup3rS3cret!", GitSecretRules.ConnectionStringPassword)]
    [InlineData("Server=db;Password='p;w'", GitSecretRules.ConnectionStringPassword)]
    [InlineData("Data Source=db;Pwd=\"x y\";", GitSecretRules.ConnectionStringPassword)]
    [InlineData("Server=db;Database=x;Pwd = 'Sup3r' ;", GitSecretRules.ConnectionStringPassword)]
    [InlineData("DefaultEndpointsProtocol=https;AccountKey='abcdefghijklmnopqrstuvwxyz0123456789=='", GitSecretRules.AzureStorageKey)]
    [InlineData("AccountKey = \"abcdefghijklmnopqrstuvwxyz0123456789==\"", GitSecretRules.AzureStorageKey)]
    [InlineData("SharedAccessSignature='sv=2020-08-04&sig=abcdefghij'", GitSecretRules.SharedAccessSignature)]
    public void Each_rule_finds_its_secret(string text, string rule)
    {
        var found = Scan("// header\n" + text);
        found.Should().Contain(f => f.Rule == rule && f.Line == 2 && f.Path == "src/Acme/WebResources/x.js");
    }

    [Theory]
    [InlineData("ghp_short")]
    [InlineData("AKIA123")]
    [InlineData("the Password field of the form")]
    [InlineData("var password = readPassword();")]
    [InlineData("password = 'abc'")]
    [InlineData("Password = secretValue")]
    [InlineData("Enter your Password = then press OK")]
    [InlineData("Server=db;Database=x;Password=")]
    [InlineData("-----BEGIN CERTIFICATE-----")]
    public void Ordinary_text_is_clean(string text) => Scan(text).Should().BeEmpty();

    [Fact]
    public void Binary_files_are_not_scanned()
    {
        var content = Encoding.UTF8.GetBytes("AKIAIOSFODNN7EXAMPLE").Concat(new byte[] { 0 }).ToArray();
        GitSecretScanner.Scan(new Dictionary<string, byte[]> { ["a.bin"] = content }).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Utf16LE")]
    [InlineData("Utf16BE")]
    public void Utf16_text_files_are_scanned(string encoding)
    {
        var enc = encoding == "Utf16LE" ? new UnicodeEncoding(false, true) : new UnicodeEncoding(true, true);
        var content = enc.GetPreamble().Concat(enc.GetBytes("// x\nkey = AKIAIOSFODNN7EXAMPLE")).ToArray();
        GitSecretScanner.Scan(new Dictionary<string, byte[]> { ["a.js"] = content }).Select(f => (f.Line, f.Rule)).Should().Equal((2, GitSecretRules.AwsAccessKey));
    }

    [Fact]
    public void Lines_are_one_based_and_findings_are_ordered()
    {
        var files = new Dictionary<string, byte[]> { ["b.js"] = B("x\nx\nAKIAIOSFODNN7EXAMPLE"), ["a.js"] = B("ghp_abcdefghijklmnopqrstuvwxyz0123456789\r\nok") };
        GitSecretScanner.Scan(files).Select(f => (f.Path, f.Line, f.Rule)).Should().Equal(("a.js", 1, GitSecretRules.GitHubToken), ("b.js", 3, GitSecretRules.AwsAccessKey));
    }

    [Fact]
    public void Finding_never_contains_the_value()
    {
        const string token = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";
        const string password = "Sup3rS3cret!";
        var found = Scan($"var a = '{token}';\nServer=db;Password={password};");
        found.Should().HaveCount(2);
        foreach (var finding in found)
        {
            var text = finding.ToString() + System.Text.Json.JsonSerializer.Serialize(finding);
            text.Should().NotContain(token).And.NotContain(password).And.NotContain("abcdefghij");
            typeof(GitSecretFinding).GetProperties().Select(p => p.Name).Should().BeEquivalentTo("Path", "Line", "Rule");
        }
    }
}

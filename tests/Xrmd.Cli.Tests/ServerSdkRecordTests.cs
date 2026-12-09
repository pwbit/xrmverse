using System.Net;
using System.Text.Json;
using FluentAssertions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Cli.Commands;
using Xrmd.Cli.Config;
using Xrmd.Cli.Server;

namespace Xrmd.Cli.Tests;

/// <summary>
/// The SDK each organization records in its database, read through <c>GET /admin/orgs</c> of any running organization and compared
/// with <c>.env</c> by <c>server org add</c>, <c>up</c>, <c>upgrade</c>, <c>status</c> and <c>doctor</c> (S.2m2, Decision 9).
/// </summary>
public sealed class ServerSdkRecordTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "xrmd-server-sdk-record-tests", Guid.NewGuid().ToString("N"));

    /// <summary>What <c>GET /admin/orgs</c> answers.</summary>
    public enum OrgsAnswer
    {
        /// <summary>No such endpoint (404): the baseline of an older server or of no handler at all.</summary>
        Missing,
        /// <summary>The rows of <see cref="_records"/>, with their <c>sdkMode</c>.</summary>
        Records,
        Unreachable,
        Unauthorized,
        /// <summary>An array whose rows have no <c>sdkMode</c> (a server older than S.2m2).</summary>
        WithoutSdkMode,
        /// <summary>Never answers: the lookup's time limit ends it.</summary>
        Hang,
    }

    /// <summary>The recorded SDK of each database, as the server's rows carry it (<c>standard</c>, <c>none</c> or null).</summary>
    private readonly Dictionary<string, string?> _records = new(StringComparer.Ordinal);

    private OrgsAnswer _answer = OrgsAnswer.Records;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private string EnvPath => Path.Combine(_dir, ".env");
    private string ComposePath => Path.Combine(_dir, "docker-compose.yml");

    /// <summary>A CLI whose servers answer health, doctor and <c>GET /admin/orgs</c> (as <see cref="_answer"/> says).</summary>
    private TestCli NewCli()
    {
        var cli = new TestCli();
        cli.Handler = new FakeHandler(Respond) { Hang = r => _answer == OrgsAnswer.Hang && r.RequestUri!.AbsolutePath == "/admin/orgs" };
        return cli;
    }

    /// <summary>Organizations whose servers refuse every connection (a stopped or crashed process).</summary>
    private readonly HashSet<int> _down = [];

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (_down.Contains(request.RequestUri.Port)) throw new HttpRequestException("Connection refused");
        if (path == "/admin/health") return FakeHandler.Json(HttpStatusCode.OK, """{"status":"Healthy"}""");
        if (path == "/admin/doctor") return FakeHandler.Json(HttpStatusCode.OK, """{"checks":[{"name":"database","status":"ok","detail":"Reachable."}]}""");
        if (path != "/admin/orgs") return new HttpResponseMessage(HttpStatusCode.NotFound);
        return _answer switch
        {
            OrgsAnswer.Missing => new HttpResponseMessage(HttpStatusCode.NotFound),
            OrgsAnswer.Unreachable => throw new HttpRequestException("Connection refused"),
            OrgsAnswer.Unauthorized => FakeHandler.Json(HttpStatusCode.Unauthorized, """{"error":{"code":"0x80040220","message":"Unauthorized."}}"""),
            OrgsAnswer.WithoutSdkMode => FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(
                _records.Keys.Select(db => new { name = db, database = db, schemaVersion = 23, served = true }))),
            _ => FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(
                _records.Select(r => new { name = r.Key, database = r.Key, schemaVersion = 23, served = true, sdkMode = r.Value }))),
        };
    }

    /// <summary>The installation of the tests: <c>acme</c> on the Microsoft SDK and <c>zenith</c> on the xrmverse SDK, both recorded as in .env.</summary>
    private async Task SetUpAsync(TestCli cli, bool withZenith = true)
    {
        (await cli.RunAsync(["server", "init", "--dir", _dir, "--org", "acme", "--accept-sql-server-eula"])).Should().Be(0, cli.Err.ToString());
        FakeSdk.Install(_dir);
        _records["acme"] = "standard";
        if (!withZenith) return;
        var saved = _answer;
        _answer = OrgsAnswer.Missing;
        cli.Process = new FakeProcessRunner();
        (await cli.RunAsync("server", "org", "add", "zenith", "--sdk-free", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        _answer = saved;
        _records["zenith"] = "none";
    }

    private OrgEntry Org(string name) => Installation.Load(_dir).Orgs.Single(o => o.Name == name);

    private static string Lines(params string[] lines) => string.Concat(lines.Select(l => l + Environment.NewLine));

    private static int OrgsRequests(TestCli cli) => cli.Handler.Requests.Count(r => r.RequestUri!.AbsolutePath == "/admin/orgs");

    [Theory]
    [InlineData("none", false)]
    [InlineData("standard", true)]
    public async Task Org_add_over_a_kept_database_of_the_other_sdk_is_refused(string recorded, bool sdkFree)
    {
        using var cli = NewCli();
        await SetUpAsync(cli, withZenith: false);
        _records["zenith"] = recorded; // kept from an organization removed with `server org remove`
        var envBefore = File.ReadAllBytes(EnvPath);
        var composeBefore = File.ReadAllBytes(ComposePath);
        var runner = new FakeProcessRunner();
        cli.Process = runner;
        string[] add = ["server", "org", "add", "zenith", "--dir", _dir, .. sdkFree ? new[] { "--sdk-free" } : []];

        (await cli.RunAsync(add)).Should().Be(2);

        var mode = recorded == "none" ? SdkMode.None : SdkMode.Standard;
        cli.Err.ToString().Should().Be(Lines(ServerCommands.KeptDatabaseSdk("zenith", mode)));
        File.ReadAllBytes(EnvPath).Should().Equal(envBefore);
        File.ReadAllBytes(ComposePath).Should().Equal(composeBefore);
        runner.Calls.Should().BeEmpty();
        new ProfileStore(cli.ConfigDir).Load().Profiles.Should().NotContainKey("zenith");

        // The choice the record holds serves it, as before.
        string[] matching = ["server", "org", "add", "zenith", "--dir", _dir, .. sdkFree ? [] : new[] { "--sdk-free" }];
        (await cli.RunAsync(matching)).Should().Be(0, cli.Err.ToString());
        Org("zenith").SdkMode.Should().Be(mode);
        runner.Calls.Should().ContainSingle();
    }

    [Fact]
    public void Kept_database_text()
    {
        ServerCommands.KeptDatabaseSdk("zenith", SdkMode.None).Should().Be(
            "The database 'zenith' is kept from an organization that used the xrmverse SDK, as recorded in it, and the SDK of an organization " +
            "is fixed at creation. Run `xrmd server org add zenith --sdk-free` to serve it, or delete the database first with " +
            "`xrmd org delete zenith`. Nothing was written.");
        ServerCommands.KeptDatabaseSdk("zenith", SdkMode.Standard).Should().Contain("used the Microsoft SDK")
            .And.Contain("Run `xrmd server org add zenith` to serve it");
    }

    [Fact]
    public async Task Up_refuses_an_organization_whose_env_differs_from_its_record()
    {
        using var cli = NewCli();
        await SetUpAsync(cli);
        var envBefore = File.ReadAllBytes(EnvPath);
        var composeBefore = File.ReadAllBytes(ComposePath);
        var runner = new FakeProcessRunner();
        cli.Process = runner;
        var installation = Installation.Load(_dir);

        _records["acme"] = "none";
        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(5);
        var acme = ServerCommands.SdkRecordMismatch(installation, Org("acme"), SdkMode.None);
        acme.Should().Be($"{EnvPath}: the organization 'acme' uses the xrmverse SDK, as recorded in its database, but .env gives it the " +
                         $"Microsoft SDK. The SDK of an organization is fixed at creation: set ORG_ACME_SDK_MODE=none in .env. See {SdkFreeMessages.DocsLink}");
        cli.Err.ToString().Should().Be(Lines(acme + ServerCommands.UpNothingDone));

        _records["acme"] = "standard";
        _records["zenith"] = "standard";
        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(5);
        var zenith = ServerCommands.SdkRecordMismatch(installation, Org("zenith"), SdkMode.Standard);
        zenith.Should().Contain("'zenith' uses the Microsoft SDK").And.Contain("but .env gives it the xrmverse SDK")
            .And.Contain("fixed at creation: remove ORG_ZENITH_SDK_MODE from .env.");
        cli.Err.ToString().Should().Be(Lines(zenith + ServerCommands.UpNothingDone));

        _records["acme"] = "none";
        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(5);
        cli.Err.ToString().Should().Be(Lines(acme + ServerCommands.UpNothingDone, zenith + ServerCommands.UpNothingDone));

        File.ReadAllBytes(EnvPath).Should().Equal(envBefore);
        File.ReadAllBytes(ComposePath).Should().Equal(composeBefore);
        runner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Upgrade_refuses_before_pulling()
    {
        using var cli = NewCli();
        await SetUpAsync(cli);
        var envBefore = File.ReadAllBytes(EnvPath);
        var runner = new FakeProcessRunner();
        cli.Process = runner;
        _records["acme"] = "none";

        (await cli.RunAsync("server", "upgrade", "--dir", _dir)).Should().Be(5);

        cli.Err.ToString().Should().Be(Lines(
            ServerCommands.SdkRecordMismatch(Installation.Load(_dir), Org("acme"), SdkMode.None) + ServerCommands.UpgradeNothingDone));
        runner.Calls.Should().BeEmpty();
        File.ReadAllBytes(EnvPath).Should().Equal(envBefore);
    }

    [Fact]
    public async Task Status_reports_a_record_that_differs_from_env()
    {
        using var cli = NewCli();
        await SetUpAsync(cli);

        (await cli.RunAsync("server", "status", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        cli.Err.ToString().Should().BeEmpty();
        var table = cli.Out.ToString();

        _records["acme"] = "none";
        (await cli.RunAsync("server", "status", "--dir", _dir)).Should().Be(1);
        cli.Out.ToString().Should().Be(table);
        cli.Err.ToString().Should().Be(Lines(ServerCommands.SdkRecordMismatch(Installation.Load(_dir), Org("acme"), SdkMode.None)));
    }

    [Fact]
    public async Task Doctor_shows_the_sdk_record_check()
    {
        using var cli = NewCli();
        await SetUpAsync(cli);

        (await cli.RunAsync("server", "doctor", "--dir", _dir, "-o", "json")).Should().Be(0, cli.Err.ToString());
        var check = SdkRecordCheck(cli.Out.ToString(), "acme");
        check.GetProperty("status").GetString().Should().Be("ok");
        check.GetProperty("detail").GetString().Should().Be("Recorded in the database: the Microsoft SDK, as in .env.");
        SdkRecordCheck(cli.Out.ToString(), "zenith").GetProperty("detail").GetString()
            .Should().Be("Recorded in the database: the xrmverse SDK, as in .env.");

        _records["acme"] = "none";
        (await cli.RunAsync("server", "doctor", "--dir", _dir, "-o", "json")).Should().Be(1);
        check = SdkRecordCheck(cli.Out.ToString(), "acme");
        check.GetProperty("status").GetString().Should().Be("error");
        check.GetProperty("detail").GetString().Should().Be(ServerCommands.SdkRecordMismatch(Installation.Load(_dir), Org("acme"), SdkMode.None));
        cli.Err.ToString().Should().Contain("acme (sdk-record)");

        (await cli.RunAsync("server", "doctor", "--dir", _dir)).Should().Be(1);
        cli.Out.ToString().Should().MatchRegex(@"acme\s+http://localhost:5001/\s+error: sdk-record");
    }

    private static JsonElement SdkRecordCheck(string output, string org)
    {
        using var doc = JsonDocument.Parse(output);
        return doc.RootElement.EnumerateArray().Single(r => r.GetProperty("org").GetString() == org)
            .GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "sdk-record").Clone();
    }

    public static TheoryData<string, OrgsAnswer> NoRecordCases()
    {
        var data = new TheoryData<string, OrgsAnswer>();
        foreach (var command in new[] { "org add", "up", "upgrade", "status", "doctor" })
        foreach (var answer in new[] { OrgsAnswer.Unreachable, OrgsAnswer.Unauthorized, OrgsAnswer.WithoutSdkMode, OrgsAnswer.Hang })
            data.Add(command, answer);
        return data;
    }

    /// <summary>Review Focus 5: with no record to tell, each command behaves and prints exactly as with no <c>GET /admin/orgs</c> at all.</summary>
    [Theory]
    [MemberData(nameof(NoRecordCases))]
    public async Task Commands_go_on_when_no_organization_can_tell_the_record(string command, OrgsAnswer answer)
    {
        var baseline = await RunOnFreshInstallationAsync(command, OrgsAnswer.Missing);
        var result = await RunOnFreshInstallationAsync(command, answer);

        result.Should().Be(baseline);
        (result.Out + result.Err).Should().NotContain("recorded");
    }

    private async Task<(int Exit, string Out, string Err)> RunOnFreshInstallationAsync(string command, OrgsAnswer answer)
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
        _records.Clear();
        _answer = OrgsAnswer.Missing;
        using var cli = NewCli();
        // A hung GET /admin/orgs ends at the lookup's time limit (S.2m2, Decision 9); the baseline runs with the same limit.
        cli.OrgProbeTimeout = TimeSpan.FromMilliseconds(200);
        await SetUpAsync(cli, withZenith: command != "org add");
        // The env disagrees with what a record would say: only a record could refuse it.
        _records["acme"] = "none";
        _records["zenith"] = "standard";
        _answer = answer;
        cli.Process = new FakeProcessRunner();
        string[] args = command switch
        {
            "org add" => ["server", "org", "add", "zenith", "--dir", _dir],
            "up" => ["server", "up", "--dir", _dir],
            "upgrade" => ["server", "upgrade", "--dir", _dir],
            "status" => ["server", "status", "--dir", _dir],
            _ => ["server", "doctor", "--dir", _dir],
        };
        var exit = await cli.RunAsync(args);
        return (exit, cli.Out.ToString(), cli.Err.ToString());
    }

    /// <summary>
    /// <c>status</c> and <c>doctor</c> ask <c>GET /admin/orgs</c> only of the organizations whose own probe answered, so that one that
    /// does not answer costs one probe time, not two.
    /// </summary>
    [Theory]
    [InlineData("status")]
    [InlineData("doctor")]
    public async Task Status_and_doctor_ask_only_the_organizations_that_answered(string command)
    {
        using var cli = NewCli();
        await SetUpAsync(cli);
        _down.Add(Org("acme").Port);
        _records["zenith"] = "standard";
        cli.Handler.Requests.Clear();

        (await cli.RunAsync("server", command, "--dir", _dir)).Should().Be(1);

        cli.Handler.Requests.Where(r => r.RequestUri!.AbsolutePath == "/admin/orgs").Select(r => r.RequestUri!.Port)
            .Should().Equal(Org("zenith").Port);
        cli.Err.ToString().Should().Contain(command == "status"
            ? ServerCommands.SdkRecordMismatch(Installation.Load(_dir), Org("zenith"), SdkMode.Standard)
            : "zenith (sdk-record)");
    }

    [Fact]
    public async Task The_lookup_stops_at_the_first_organization_that_answers()
    {
        using var cli = NewCli();
        await SetUpAsync(cli);
        var store = new ProfileStore(cli.ConfigDir);
        var original = File.ReadAllText(store.FilePath);
        var config = store.Load();
        config.Profiles.Remove("acme");
        store.Save(config);
        cli.Process = new FakeProcessRunner();
        cli.Handler.Requests.Clear();

        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());

        var orgs = cli.Handler.Requests.Where(r => r.RequestUri!.AbsolutePath == "/admin/orgs").ToList();
        orgs.Should().ContainSingle();
        orgs[0].RequestUri!.Port.Should().Be(Org("zenith").Port);

        // Both organizations answer: the first in XRMD_ORGS order is asked, and the lookup stops there.
        File.WriteAllText(store.FilePath, original);
        cli.Handler.Requests.Clear();
        (await cli.RunAsync("server", "up", "--dir", _dir)).Should().Be(0, cli.Err.ToString());
        OrgsRequests(cli).Should().Be(1);
        cli.Handler.Requests.Single(r => r.RequestUri!.AbsolutePath == "/admin/orgs").RequestUri!.Port.Should().Be(Org("acme").Port);
    }
}

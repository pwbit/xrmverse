using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Core.EnvironmentVariables;
using Xrmd.Core.Errors;
using Xrmd.Core.Secrets;
using Xrmd.Metadata;
using Xrmd.Files;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.Workflows.Custom;

namespace Xrmd.Admin;

/// <summary>One line of the doctor report; <c>Status</c> is <c>ok</c>, <c>warning</c> or <c>error</c>.</summary>
public sealed record DoctorCheck(string Name, string Status, string Detail);

/// <summary>
/// The checks of <c>GET /admin/doctor</c>: database, migrations and auth (from <see cref="HealthReport"/>), the async worker,
/// the Microsoft SDK, the optional workflow SDK and, for each registered plug-in assembly, whether every assembly it references can be resolved.
/// </summary>
public sealed class DoctorReport(HealthReport health, IServiceProvider services, IOptions<PipelineOptions> pipeline, IFileStore fileStore, FileStoreOptions fileOptions)
{
    /// <summary>How long the file store may take to answer before the check is an error.</summary>
    public static readonly TimeSpan DefaultFileStoreTimeout = TimeSpan.FromSeconds(10);

    public const string Ok = "ok";
    public const string Warning = "warning";
    public const string Error = "error";

    /// <summary>The time the file store check may take; settable so a test need not wait the default.</summary>
    public TimeSpan FileStoreTimeout { get; set; } = DefaultFileStoreTimeout;

    public async Task<IReadOnlyList<DoctorCheck>> GetAsync(CancellationToken ct)
    {
        var status = await health.GetAsync(ct);
        var checks = new List<DoctorCheck>();
        var reachable = status.Status == HealthReport.Healthy;
        checks.Add(reachable
            ? new("database", Ok, $"Connected to '{status.Database}' (organization '{status.Organization}').")
            : new("database", Error, $"The database '{status.Database}' is unreachable or not set up."));
        checks.Add(!reachable
            ? new("migrations", Error, "Cannot read the schema version: the database is unavailable.")
            : status.PendingMigrations == 0
                ? new("migrations", Ok, $"Schema version {status.SchemaVersion.ToString(CultureInfo.InvariantCulture)}, no pending migrations.")
                : new("migrations", Warning, $"Schema version {status.SchemaVersion.ToString(CultureInfo.InvariantCulture)}, {status.PendingMigrations.ToString(CultureInfo.InvariantCulture)} pending migration(s)."));
        checks.Add(status.AuthMode switch
        {
            "Entra" => new("auth", Ok, "Auth:Mode is Entra."),
            "Development" => new("auth", Warning, "Auth:Mode is Development: locally signed tokens are accepted; do not use it in production."),
            var other => new("auth", Error, $"Auth:Mode is '{other}': no token validation is configured."),
        });
        // Plan 2.7b, ruling Q3 (#299): a 2.7a PostgreSQL organization's key whose rows must be fixed before it compares text keys.
        foreach (var conflict in status.TextKeyConflicts)
            checks.Add(new($"textKey:{conflict.Table}.{conflict.Key}", Warning, conflict.Message));
        checks.Add(pipeline.Value.AsyncWorkerEnabled
            ? new("asyncWorker", Ok, "The asynchronous job worker is enabled.")
            : new("asyncWorker", Warning, "Pipeline:AsyncWorkerEnabled is false: asynchronous steps are queued but never run."));
        if (status.SdkMode == SdkModes.ToSetting(SdkMode.None))
        {
            // Plan S.2a; S.2m1, Decision 9: an organization on the xrmverse SDK loads no Microsoft SDK, so there is nothing to check,
            // and nothing here may touch an SDK type.
            checks.Add(new("sdk", Ok, SdkFreeMessages.NotUsed));
            checks.Add(new("sdk-workflow", Ok, SdkFreeMessages.NotUsed));
        }
        else
        {
            checks.Add(SdkCheck());
            checks.Add(WorkflowSdkCheck());
        }

        checks.Add(await FileStoreCheckAsync(ct));
        if (reachable) checks.AddRange(await PluginAssembliesAsync(ct));
        if (reachable) checks.AddRange(await GitBindingCheckAsync(ct));
        if (reachable) checks.AddRange(await EnvironmentVariableSecretsCheckAsync(ct));
        return checks;
    }

    /// <summary>
    /// The secret environment variables (plan X.18), check <c>envvarSecrets</c>: a <c>warning</c> when <c>XRMD_SECRETS_KEY</c> is not set and
    /// secrets are stored; an <c>error</c> naming the variables (schema names) whose secret cannot be decrypted with the installation's key
    /// (key changed?). No check at all without stored secrets; <c>ok</c> when every one decrypts. Each secret is decrypted to prove it can
    /// be and dropped: no detail carries a value, a ciphertext or a key id. Then check <c>envvarPlainSecrets</c> (final review): a
    /// <c>warning</c> naming the Secret variables of store 1 whose value row still holds text in its <c>value</c> column (written before
    /// X.18), never the text; no check when there are none.
    /// </summary>
    public async Task<IReadOnlyList<DoctorCheck>> EnvironmentVariableSecretsCheckAsync(CancellationToken ct)
    {
        var checks = new List<DoctorCheck>();
        try
        {
            await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
            var session = new DataSession(conn, null);
            var plain = await EnvironmentVariableSecrets.PlainValueNamesAsync(session, ct);
            if (plain.Count > 0)
                checks.Add(new("envvarPlainSecrets", Warning,
                    "These secret environment variables still hold their value as plain text, written before secrets were encrypted: set each again with 'xrmd envvar set <name>', which encrypts it and clears the text: "
                    + string.Join(", ", plain)));
            var count = await EnvironmentVariableSecrets.CountAsync(session, ct);
            if (count == 0) return checks;
            var protector = services.GetRequiredService<SecretProtectorHolder>().Protector;
            if (protector is null)
            {
                checks.Add(new("envvarSecrets", Warning,
                    $"{SecretProtector.KeySetting} is not set but {count.ToString(CultureInfo.InvariantCulture)} secret environment variable value(s) are stored: they cannot be read. Restore the key that encrypted them; with a new key, each secret must be set again with 'xrmd envvar set'."));
                return checks;
            }

            var organization = await EnvironmentVariableSecrets.OrganizationIdAsync(session, ct);
            var broken = await EnvironmentVariableSecrets.UndecryptableAsync(session, protector, organization, ct);
            checks.Add(broken.Count > 0
                ? new("envvarSecrets", Error,
                    "The secret of these environment variables cannot be decrypted (key changed?): set them again: "
                    + string.Join(", ", await EnvironmentVariableSecrets.SchemaNamesAsync(session, broken, ct)))
                : new("envvarSecrets", Ok, $"{count.ToString(CultureInfo.InvariantCulture)} secret environment variable value(s) decrypt."));
        }
        catch (DbException ex)
        {
            checks.Add(new("envvarSecrets", Error, "Cannot read the secret environment variables: " + ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            checks.Add(new("envvarSecrets", Error, ex.Message));
        }

        return checks;
    }

    /// <summary>
    /// The Git bindings (plan X.17a): for each binding <c>ok</c> when its credential decrypts with the installation's key, <c>error</c>
    /// "credential cannot be decrypted (key changed?)" when it does not; a <c>warning</c> when its solution no longer exists; one <c>warning</c> when <c>XRMD_SECRETS_KEY</c> is not set and
    /// bindings exist. No check at all without bindings. The credential is decrypted to prove it can be and dropped: no detail carries it.
    /// </summary>
    public async Task<IReadOnlyList<DoctorCheck>> GitBindingCheckAsync(CancellationToken ct)
    {
        var checks = new List<DoctorCheck>();
        try
        {
            var store = services.GetRequiredService<GitBindingStore>();
            await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
            var session = new DataSession(conn, null);
            var bindings = await store.ListAsync(session, ct);
            if (bindings.Count == 0) return checks;
            var protector = services.GetRequiredService<SecretProtectorHolder>().Protector;
            if (protector is null)
            {
                checks.Add(new("gitBindings", Warning,
                    $"{SecretProtector.KeySetting} is not set but {bindings.Count.ToString(CultureInfo.InvariantCulture)} solution(s) are bound to a Git repository: their credentials cannot be used. Run 'xrmd server upgrade' to create the key."));
                return checks;
            }

            var organization = await GitEndpoints.OrganizationIdAsync(session, ct);
            foreach (var binding in bindings)
            {
                var name = "gitBinding:" + binding.Solution;
                if (!await SolutionExistsAsync(session, binding.SolutionId, ct))
                {
                    checks.Add(new(name, Warning,
                        $"The solution no longer exists: run 'xrmd solution git unbind {binding.Solution}' to remove its binding and credential."));
                    continue;
                }

                var credential = await store.GetCredentialAsync(session, binding.SolutionId, ct);
                if (credential is null)
                {
                    checks.Add(new(name, Error, "The binding has no credential."));
                    continue;
                }

                try
                {
                    _ = protector.Unprotect(GitEndpoints.CredentialPurpose, organization, credential.ProtectedValue);
                    checks.Add(new(name, Ok, $"credential decrypts (key {protector.KeyId})"));
                }
                catch (SecretProtectionException)
                {
                    // Not the exception's message: it names key ids, which is more than the report needs.
                    checks.Add(new(name, Error, "credential cannot be decrypted (key changed?)"));
                    await QueueCheckAsync(session, binding, checks, ct);
                    continue;
                }

                if (await RemoteCheckAsync(session, binding, checks, ct))
                {
                    await ProtectionCheckAsync(session, binding, checks, ct);
                    await ChecksCheckAsync(session, binding, checks, ct);
                }
                await QueueCheckAsync(session, binding, checks, ct);
            }

            await WorkerCheckAsync(session, bindings, checks, ct);
        }
        catch (DbException ex)
        {
            checks.Add(new("gitBindings", Error, "Cannot read the Git bindings: " + ex.Message));
        }
        catch (XrmdFaultException ex)
        {
            checks.Add(new("gitBindings", Error, ex.Message));
        }

        return checks;
    }

    /// <summary>How long one call to a Git host may take in the report.</summary>
    private static readonly TimeSpan GitHostTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// <c>gitRemote:{solution}</c> (plan X.17b): the host answers for the bound branch with the stored credential (<c>BranchHeadAsync</c>). Ok with the
    /// short head; a warning when the host cannot be reached or the branch does not exist; an error when the credential is refused. The details are
    /// fixed texts: never the host's answer, never the credential. True when the remote answered with a head.
    /// </summary>
    private async Task<bool> RemoteCheckAsync(DataSession session, GitBinding binding, List<DoctorCheck> checks, CancellationToken ct)
    {
        var name = "gitRemote:" + binding.Solution;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GitHostTimeout);
        try
        {
            var client = await services.GetRequiredService<GitHostConnector>().CreateAsync(session, binding, timeout.Token);
            var head = await client.BranchHeadAsync(binding.Branch, timeout.Token);
            if (head is null)
            {
                checks.Add(new(name, Warning, $"The remote is reachable and accepts the credential, but the branch '{binding.Branch}' does not exist."));
                return false;
            }
            checks.Add(new(name, Ok, $"remote reachable, credential accepted ('{binding.Branch}' at {(head.Length > 8 ? head[..8] : head)})"));
            return true;
        }
        catch (GitHostAuthException)
        {
            checks.Add(new(name, Error, "The host refused the credential (expired, revoked or without access to the repository): run 'xrmd solution git credential " + binding.Solution + "'."));
        }
        catch (GitHostUnavailableException)
        {
            checks.Add(new(name, Warning, "The remote cannot be reached right now (network, host outage or rate limit)."));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            checks.Add(new(name, Warning, $"The remote did not answer within {GitHostTimeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)} seconds."));
        }
        catch (Exception ex) when (ex is GitHostConflictException or GitHostRequestException or XrmdFaultException)
        {
            checks.Add(new(name, Warning, "The remote check failed (" + ex.GetType().Name + ")."));
        }
        return false;
    }

    /// <summary><c>gitProtection:{solution}</c>: the bound branch is protected on the host (ok), is not (warning), or the host cannot tell (warning "cannot confirm").</summary>
    private async Task ProtectionCheckAsync(DataSession session, GitBinding binding, List<DoctorCheck> checks, CancellationToken ct)
    {
        var name = "gitProtection:" + binding.Solution;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GitHostTimeout);
        try
        {
            var client = await services.GetRequiredService<GitHostConnector>().CreateAsync(session, binding, timeout.Token);
            checks.Add(await client.IsProtectedAsync(binding.Branch, timeout.Token) switch
            {
                true => new(name, Ok, $"'{binding.Branch}' is protected."),
                false => new(name, Warning, $"'{binding.Branch}' is not protected: an edit session cannot start until it is (protect it on the host)."),
                null => new(name, Warning, $"Cannot confirm that '{binding.Branch}' is protected: the host does not tell, or the credential cannot read the protection. An edit session cannot start until it can be confirmed."),
            });
        }
        catch (Exception ex) when (ex is GitHostAuthException or GitHostUnavailableException or GitHostConflictException or GitHostRequestException or XrmdFaultException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            checks.Add(new(name, Warning, $"Cannot confirm that '{binding.Branch}' is protected: the host did not answer ({ex.GetType().Name})."));
        }
    }

    /// <summary>
    /// <c>gitChecks:{solution}</c> (plan X.17c): ok when the host requires the check <c>xrmverse-solution-checks</c> on the bound branch; a warning when it does
    /// not (with the command that proposes the file) or cannot tell (GitLab, or a credential that cannot read the protection).
    /// </summary>
    private async Task ChecksCheckAsync(DataSession session, GitBinding binding, List<DoctorCheck> checks, CancellationToken ct)
    {
        var name = "gitChecks:" + binding.Solution;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GitHostTimeout);
        try
        {
            var client = await services.GetRequiredService<GitHostConnector>().CreateAsync(session, binding, timeout.Token);
            checks.Add(GitChecksService.Contains(await client.RequiredChecksAsync(binding.Branch, timeout.Token)) switch
            {
                true => new(name, Ok, $"'{GitChecksTemplates.CheckName}' is a required check of '{binding.Branch}'."),
                false => new(name, Warning, $"'{GitChecksTemplates.CheckName}' is not a required check of '{binding.Branch}': run 'xrmd solution git checks {binding.Solution}' to propose the file, then require the check on the host."),
                null => new(name, Warning, $"Cannot confirm that '{GitChecksTemplates.CheckName}' is a required check of '{binding.Branch}': the host does not tell, or the credential cannot read the protection."),
            });
        }
        catch (Exception ex) when (ex is GitHostAuthException or GitHostUnavailableException or GitHostConflictException or GitHostRequestException or XrmdFaultException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            checks.Add(new(name, Warning, $"Cannot confirm that '{GitChecksTemplates.CheckName}' is a required check of '{binding.Branch}': the host did not answer ({ex.GetType().Name})."));
        }
    }

    /// <summary>
    /// <c>gitQueue:{solution}</c>: for the open session of the binding, warning with counts when rows are <c>held</c> (a secret was found) or
    /// <c>failed</c>, and when a finish is retrying (with its last error, which is a fixed text); ok otherwise. No check without an open session.
    /// </summary>
    private async Task QueueCheckAsync(DataSession session, GitBinding binding, List<DoctorCheck> checks, CancellationToken ct)
    {
        var open = await services.GetRequiredService<GitSessionStore>().GetActiveAsync(session, binding.SolutionId, ct);
        if (open is null) return;
        var rows = await services.GetRequiredService<GitCommitQueueStore>().ListAsync(session, open.SessionId, ct);
        int Count(string state) => rows.Count(r => r.State == state);
        var (pending, running, held, failed) = (Count("pending"), Count("running"), Count("held"), Count("failed"));
        var name = "gitQueue:" + binding.Solution;
        var problems = new List<string>();
        if (held > 0) problems.Add($"{held.ToString(CultureInfo.InvariantCulture)} held (a secret was found: remove it, the next snapshot commits)");
        if (failed > 0)
            problems.Add($"{failed.ToString(CultureInfo.InvariantCulture)} failed ({rows.Where(r => r.State == "failed").Select(r => r.LastError).FirstOrDefault(e => !string.IsNullOrEmpty(e)) ?? "see the status"}; fix the cause, then set the credential again or break the session)");
        if (open.State == GitSessionStates.Finishing && open.FinishRetryOn is not null)
            problems.Add($"the finish is retrying (attempt {open.FinishAttempts.ToString(CultureInfo.InvariantCulture)}: {open.LastError ?? "the host could not be reached"})");
        var oldest = rows.Where(r => r.State is "pending" or "running").Select(r => (DateTime?)r.EnqueuedOn).Min();
        var state = $"session {open.State}, {pending.ToString(CultureInfo.InvariantCulture)} pending, {running.ToString(CultureInfo.InvariantCulture)} running"
            + (oldest is { } o ? $", oldest waiting since {o:u}" : "");
        checks.Add(problems.Count == 0 ? new(name, Ok, state) : new(name, Warning, state + "; " + string.Join("; ", problems)));
    }

    /// <summary><c>gitWorker</c>: a warning when <c>Git:CommitWorkerEnabled</c> is false while a session is open (the commits are never pushed).</summary>
    private async Task WorkerCheckAsync(DataSession session, IReadOnlyList<GitBinding> bindings, List<DoctorCheck> checks, CancellationToken ct)
    {
        var enabled = services.GetService<IConfiguration>()?.GetValue<bool?>("Git:CommitWorkerEnabled") ?? true;
        if (enabled) return;
        var sessionStore = services.GetRequiredService<GitSessionStore>();
        foreach (var binding in bindings)
        {
            if (await sessionStore.GetActiveAsync(session, binding.SolutionId, ct) is null) continue;
            checks.Add(new("gitWorker", Warning, "Git:CommitWorkerEnabled is false while an edit session is open: changes are queued but never committed to the repository."));
            return;
        }
    }

    private static async Task<bool> SolutionExistsAsync(DataSession session, Guid solutionId, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT COUNT(*) FROM {session.DataTable("solution")} WHERE solutionid = @id");
        cmd.AddParameter("@id", DbType.Guid, solutionId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>The configured file store (<c>Files:Store</c>, local directory by default): reachable, without writing a blob.</summary>
    private async Task<DoctorCheck> FileStoreCheckAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FileStoreTimeout);
        try
        {
            var result = await fileStore.CheckAsync(timeout.Token).WaitAsync(timeout.Token);
            return new("fileStore", result.Status switch
            {
                FileStoreStatus.Ok => Ok,
                FileStoreStatus.Warning => Warning,
                _ => Error,
            }, result.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("fileStore", Error, $"The {fileOptions.Store} file store did not answer within {FileStoreTimeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)} seconds.");
        }
        catch (Exception ex)
        {
            // The exception type only: the message of a storage SDK exception can quote a request URL or a credential.
            return new("fileStore", Error, $"The {fileOptions.Store} file store check failed ({ex.GetType().Name}).");
        }
    }

    /// <summary>The Microsoft SDK the host loaded: ok with its version and folder, error when it is not the pinned one.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DoctorCheck SdkCheck()
    {
#pragma warning disable IL3000 // the host is never a single-file app
        var location = HealthReport.SdkAssembly.Location;
#pragma warning restore IL3000
        var folder = string.IsNullOrEmpty(location) ? "(unknown folder)" : Path.GetDirectoryName(location);
        return HealthReport.SdkVersion == SdkPackage.XrmSdkFileVersion
            ? new("sdk", Ok, $"Microsoft.Xrm.Sdk {HealthReport.SdkVersion} ({SdkPackage.Id} {SdkPackage.Version}) from {folder}.")
            : new("sdk", Error, $"Microsoft.Xrm.Sdk {HealthReport.SdkVersion} from {folder} is not the one of {SdkPackage.Id} {SdkPackage.Version} ({SdkPackage.XrmSdkFileVersion}). Run 'xrmd sdk install'.");
    }

    /// <summary>
    /// The optional workflow SDK (plan 2.14, W18): ok with its version and folder, a warning when the host runs without it
    /// (custom workflow activity steps are then unsupported steps) or with one that is not the pinned package.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DoctorCheck WorkflowSdkCheck()
    {
        if (WorkflowSdk.Assembly is { } assembly)
        {
#pragma warning disable IL3000 // the host is never a single-file app
            var location = assembly.Location;
#pragma warning restore IL3000
            var from = string.IsNullOrEmpty(location) ? "(unknown folder)" : Path.GetDirectoryName(location);
            if (WorkflowSdk.Mismatch is { } mismatch)
                return new("sdk-workflow", Warning,
                    $"The workflow SDK from {from} is {mismatch}, not {SdkPackage.Workflow.Id} {SdkPackage.Workflow.Version} " +
                    $"({SdkPackage.Workflow.AssemblyName} {SdkPackage.Workflow.FileVersion}). Run 'xrmd sdk install' to reinstall it.");
            return new("sdk-workflow", Ok, $"{SdkPackage.Workflow.AssemblyName} {WorkflowSdk.Version} ({SdkPackage.Workflow.Id}) from {from}.");
        }

        var folder = SdkAssemblyResolver.Folder ?? SdkFolder.Resolve(null);
        return new("sdk-workflow", Warning,
            $"{SdkPackage.Workflow.AssemblyFileName} is not installed in {folder}: custom workflow activities cannot run. " +
            $"Run 'xrmd sdk install' to install {SdkPackage.Workflow.Id} {SdkPackage.Workflow.Version} with the SDK.");
    }

    private async Task<List<DoctorCheck>> PluginAssembliesAsync(CancellationToken ct)
    {
        var assemblies = new List<(Guid Id, string Name)>();
        try
        {
            await using (var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct))
            await using (var cmd = conn.Command("SELECT pluginassemblyid, name FROM data.pluginassembly ORDER BY name, pluginassemblyid"))
            await using (var rd = await cmd.ExecuteReaderAsync(ct))
                while (await rd.ReadAsync(ct)) assemblies.Add((rd.GetGuid(0), rd.GetString(1)));
        }
        catch (DbException ex)
        {
            return [new("pluginAssemblies", Error, "Cannot list the plug-in assemblies: " + ex.Message)];
        }

        var registry = services.GetRequiredService<StepRegistry>();
        var inspector = services.GetRequiredService<IPluginAssemblyInspector>();
        var checks = new List<DoctorCheck>();
        // Issue #70: a name is unique since registrations refuse a duplicate; rows written before that may still share one.
        var duplicates = assemblies.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => $"'{g.Key}' ({string.Join(", ", g.Select(a => a.Id))})").ToList();
        if (duplicates.Count > 0)
            checks.Add(new("pluginAssemblies", Warning,
                "Plug-in assemblies share a name; if they are the same assembly identity, their builds replace each other's loaded copy on every execution. Keep one row per name: "
                + string.Join("; ", duplicates)));
        foreach (var (id, name) in assemblies)
        {
            var check = "pluginAssembly:" + name;
            try
            {
                var missing = inspector.MissingReferences(await registry.GetAssemblyContentAsync(id, ct));
                checks.Add(missing.Count == 0
                    ? new(check, Ok, "")
                    : new(check, Error, string.Join(", ", missing)));
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or ArgumentException or InvalidOperationException or FormatException)
            {
                checks.Add(new(check, Error, "The assembly cannot be loaded: " + ex.Message));
            }
            catch (XrmdFaultException ex) when (ex.HttpStatus == 400)
            {
                // (S.2i3c2, Decision 6) The inspector refuses the assembly (an organization on the xrmverse SDK): this check is an
                // error with the refusal's text; the other checks are still reported.
                checks.Add(new(check, Error, ex.Message));
            }
        }

        return checks;
    }
}

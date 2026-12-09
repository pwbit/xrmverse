using System.Data;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin.Git.Hosts;
using Xrmd.Core.Errors;
using Xrmd.Core.Solutions;
using Xrmd.Metadata;
using Xrmd.Solution;
using Xrmd.Solution.Layers;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Admin.Git;

/// <summary>
/// What the cancel of an edit session does (plan X.17c, rule R2): the version of the solution on the bound branch (main) against the
/// organization. The lists have the shape of the uninstall and promote plans, plus <see cref="Changed"/>.
/// </summary>
/// <param name="Restored">The components main has and the organization lacks: the cancel adds them back (by name).</param>
/// <param name="Changed">The components both have with another content: the cancel changes them back to main's.</param>
/// <param name="Deleted">The components of the solution main lacks that the cancel deletes (a table's columns listed with it).</param>
/// <param name="Kept">The components of the solution main lacks that the cancel does not delete, with the reason (another solution holds
/// them, a system table, …); they only leave the solution.</param>
/// <param name="DataLoss">The tables with rows and the columns with values the deletes drop, as the uninstall computes them.</param>
/// <param name="MainCommit">The head of the bound branch the plan was made from.</param>
public sealed record GitCancelPlan(IReadOnlyList<string> Restored, IReadOnlyList<CascadeDeleted> Changed, IReadOnlyList<CascadeDeleted> Deleted,
    IReadOnlyList<CascadeKept> Kept, IReadOnlyList<DataLoss> DataLoss, string MainCommit)
{
    /// <summary>
    /// Whether two plans do the same: the same main commit, the same components restored, changed, deleted and kept, and the same tables and
    /// columns losing data (the row counts may differ, as <see cref="DataLossGuard.DemandExpected"/> compares them).
    /// </summary>
    public bool SameAs(GitCancelPlan other)
    {
        ArgumentNullException.ThrowIfNull(other);
        static bool Same<T>(IEnumerable<T> a, IEnumerable<T> b) => a.ToHashSet().SetEquals(b);
        return string.Equals(MainCommit, other.MainCommit, StringComparison.OrdinalIgnoreCase)
               && Same(Restored, other.Restored) && Same(Changed, other.Changed) && Same(Deleted, other.Deleted) && Same(Kept, other.Kept)
               && Same(DataLoss.Select(Key), other.DataLoss.Select(Key));
    }

    private static (string, string?) Key(DataLoss loss) => (loss.Table.ToLowerInvariant(), loss.Column?.ToLowerInvariant());
}

/// <summary>A cancel plan with what its apply needs: main's solution file and the components the deletes start from.</summary>
/// <param name="Plan">The plan as the caller sees it.</param>
/// <param name="MainPackage">Main's solution folder packed into a solution file (the X.13 packer): what the cancel imports.</param>
/// <param name="Removed">The components of the organization's solution that main lacks, by type and id: what the cancel deletes or keeps.</param>
/// <param name="Ordered">The deletes, in order (<see cref="ComponentRemover.ExecuteAsync"/>).</param>
internal sealed record GitCancelWork(GitCancelPlan Plan, byte[] MainPackage, IReadOnlyList<(int Type, Guid Id)> Removed, IReadOnlyList<(int Type, Guid Id)> Ordered);

/// <summary>
/// Plans the cancel of an edit session (plan X.17c, rule R2). Main's solution folder is read through <see cref="IGitHostClient"/> at the head of the
/// bound branch and packed with the X.13 packer; the organization's solution is exported, unpacked and packed the same way, so that a component
/// nobody changed has the same bytes on both sides. Both files are read with the import's reader and compared component by component (the keys and
/// payloads of the layers, <see cref="LayerPayload"/>): <c>restored</c> (main only), <c>changed</c> (another payload), and the organization-only
/// components, which the cascade's rules sort into <c>deleted</c> and <c>kept</c> (<see cref="SolutionCascadeDeleter"/>); <c>dataLoss</c> is what
/// those deletes drop (<see cref="DataLossGuard"/>). Reads only: nothing is written.
/// </summary>
public sealed class GitCancelPlanner(GitHostConnector connector, SolutionExporter exporter, IMetadataStore store, ComponentRemover remover,
    SolutionCascadeDeleter cascade, DataLossGuard dataLoss)
{
    /// <summary>The reason of a component of the organization's file that cannot be found by its key (it is kept: never deleted blindly).</summary>
    public const string NotFound = "not found in the organization";

    /// <summary>The plan of a cancel of the solution's edit session (see the class).</summary>
    /// <exception cref="XrmdFaultException">409 when main has no solution folder, cannot be packed or holds another solution, or the host refuses;
    /// 503 when the host cannot be reached.</exception>
    public async Task<GitCancelPlan> PlanAsync(DataSession s, GitBinding binding, CancellationToken ct) => (await PrepareAsync(s, binding, ct)).Plan;

    internal async Task<GitCancelWork> PrepareAsync(DataSession s, GitBinding binding, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(binding);
        var (mainCommit, mainZip) = await MainPackageAsync(s, binding, ct);
        var main = Read(mainZip, $"the solution folder on {binding.Branch}");
        if (!string.Equals(main.Solution.UniqueName, binding.Solution, StringComparison.OrdinalIgnoreCase))
            throw GitEndpoints.Conflict($"Cannot cancel: the folder '{binding.Folder}' on {binding.Branch} holds the solution '{main.Solution.UniqueName}', not '{binding.Solution}'.");
        // The organization's side goes through the same unpack and pack as the folder the worker commits.
        var org = Read(SolutionPacker.Pack(SolutionUnpacker.Unpack(await exporter.ExportAsync(s, binding.Solution, ct))), "the organization's solution");

        var mainSources = main.Sources ?? new Dictionary<(int Type, string Key), PackageComponentSource>();
        var orgSources = org.Sources ?? new Dictionary<(int Type, string Key), PackageComponentSource>();
        var meta = new ComponentIndex(store);

        var restored = new List<string>();
        foreach (var key in mainSources.Keys.Where(k => !orgSources.ContainsKey(k)).OrderBy(k => k.Type).ThenBy(k => k.Key, StringComparer.Ordinal))
            restored.Add(DisplayName(key, mainSources[key]));

        var changed = new List<CascadeDeleted>();
        foreach (var key in orgSources.Keys.Where(mainSources.ContainsKey).OrderBy(k => k.Type).ThenBy(k => k.Key, StringComparer.Ordinal))
        {
            if (Content(main, key) == Content(org, key)) continue;
            var name = await ResolveAsync(s, meta, key, ct) is { } id ? await remover.NameAsync(s, meta, key.Type, id, ct) : DisplayName(key, orgSources[key]);
            changed.Add(new CascadeDeleted(key.Type, name));
        }

        var removed = new List<(int Type, Guid Id)>();
        var unresolved = new List<CascadeKept>();
        foreach (var key in orgSources.Keys.Where(k => !mainSources.ContainsKey(k)).OrderBy(k => k.Type).ThenBy(k => k.Key, StringComparer.Ordinal))
        {
            if (await ResolveAsync(s, meta, key, ct) is { } id) removed.Add((key.Type, id));
            else unresolved.Add(new CascadeKept(key.Type, DisplayName(key, orgSources[key]), NotFound));
        }

        var (ordered, deleted, kept, losses) = await DeletionAsync(s, binding, removed, locked: false, ct);
        var plan = new GitCancelPlan(restored, changed, deleted, [.. kept, .. unresolved], losses, mainCommit);
        return new GitCancelWork(plan, mainZip, removed, ordered);
    }

    /// <summary>
    /// The deletes of <paramref name="removed"/> with the cascade's rules and the data they drop, on <paramref name="s"/>; <paramref name="locked"/>
    /// in the apply's transaction (what other solutions hold is locked, each count holds its table's shared lock until the commit).
    /// </summary>
    internal async Task<(IReadOnlyList<(int Type, Guid Id)> Ordered, IReadOnlyList<CascadeDeleted> Deleted, IReadOnlyList<CascadeKept> Kept, IReadOnlyList<DataLoss> DataLoss)>
        DeletionAsync(DataSession s, GitBinding binding, IReadOnlyList<(int Type, Guid Id)> removed, bool locked, CancellationToken ct)
    {
        if (removed.Count == 0) return ([], [], [], []);
        var deletion = await cascade.PlanComponentsAsync(s, binding.SolutionId, binding.Solution, removed, locked, ct);
        return (deletion.Ordered, deletion.Deleted, deletion.Kept, await dataLoss.FindAsync(s, deletion.Ordered, ct));
    }

    // ---- main ----------------------------------------------------------------------------------------------------------------

    /// <summary>The head of the bound branch and the solution file packed from the binding's folder at it.</summary>
    private async Task<(string Commit, byte[] Zip)> MainPackageAsync(DataSession s, GitBinding binding, CancellationToken ct)
    {
        try
        {
            var client = await connector.CreateAsync(s, binding, ct);
            var head = await client.BranchHeadAsync(binding.Branch, ct)
                       ?? throw GitEndpoints.Conflict($"Cannot cancel: the branch '{binding.Branch}' does not exist on the host.");
            var folder = binding.Folder.Trim('/');
            var prefix = folder.Length == 0 ? "" : folder + "/";
            var tree = await client.TreeAsync(head, folder, ct);
            if (!tree.ContainsKey(prefix + "Other/Solution.xml"))
                throw GitEndpoints.Conflict(
                    $"Cannot cancel: the branch '{binding.Branch}' has no solution folder at '{(folder.Length == 0 ? "/" : folder)}' (no Other/Solution.xml): there is no version to restore. Break the session instead.");
            var files = new SourceFiles();
            foreach (var path in tree.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
                files.Add(path[prefix.Length..], await client.ReadFileAsync(head, path, ct));
            try
            {
                return (head, SolutionPacker.Pack(files));
            }
            catch (XrmdFaultException ex)
            {
                throw GitEndpoints.Conflict($"Cannot cancel: the solution folder on {binding.Branch} cannot be packed: {ex.Message}");
            }
        }
        catch (GitHostUnavailableException ex)
        {
            throw new XrmdFaultException(ErrorCodes.Unexpected, "The Git host cannot be reached: " + ex.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (GitHostAuthException ex)
        {
            throw GitEndpoints.Conflict("The Git host refused the stored credential: " + ex.Message);
        }
        catch (Exception ex) when (ex is GitHostConflictException or GitHostRequestException)
        {
            throw GitEndpoints.Conflict("The Git host refused to read the bound branch: " + ex.Message);
        }
    }

    private static SolutionPackage Read(byte[] zip, string what)
    {
        try
        {
            var (solution, customizations, files) = SolutionZip.Read(zip);
            return CustomizationsReader.Read(solution, customizations, files);
        }
        catch (Exception ex) when (ex is XrmdFaultException or ArgumentException or InvalidOperationException or System.Xml.XmlException)
        {
            throw GitEndpoints.Conflict($"Cannot cancel: {what} cannot be read: {ex.Message}");
        }
    }

    // ---- components ----------------------------------------------------------------------------------------------------------

    /// <summary>The component's content as a layer holds it (its element without its subcomponents, and its files); its element when that fails.</summary>
    private static string Content(SolutionPackage package, (int Type, string Key) key)
    {
        try
        {
            return LayerPayload.From(package, key.Type, key.Key);
        }
        catch (ArgumentException)
        {
            var source = package.Sources![key];
            return source.SourceXml.ToString(SaveOptions.DisableFormatting) + "\n" + string.Join("\n",
                source.Files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + ":" + Convert.ToBase64String(f.Value)));
        }
    }

    /// <summary>How a component of a file is named: its name in its element when it has one, else its key (a name, or an id).</summary>
    private static string DisplayName((int Type, string Key) key, PackageComponentSource source)
    {
        var e = source.SourceXml;
        var name = (string?)e.Attribute("Name") ?? (string?)e.Attribute("name") ?? (string?)e.Element("Name") ?? (string?)e.Element("name")
                   ?? (string?)e.Element("LocalizedNames")?.Elements("LocalizedName").FirstOrDefault()?.Attribute("description");
        if (key.Type is ComponentType.Entity or ComponentType.Attribute) return key.Key;
        return string.IsNullOrWhiteSpace(name) ? key.Key : name.Trim();
    }

    /// <summary>The columns that hold the key of a row component named by a name in a solution file (<see cref="LayerPayload.Key"/>).</summary>
    private static readonly Dictionary<int, string> NameColumns = new()
    {
        [ComponentType.SiteMap] = "sitemapnameunique",
        [ComponentType.AppModule] = "uniquename",
        [ComponentType.CustomApi] = CustomApiTables.UniqueName,
        [ComponentType.EnvironmentVariableDefinition] = EnvironmentVariableSchema.SchemaName,
        [ComponentType.CustomControl] = CustomControlSchema.Name,
    };

    /// <summary>The id in the organization of the component of a file with that key (<see cref="LayerPayload.Key"/>); null when there is none.</summary>
    internal static async Task<Guid?> ResolveAsync(DataSession s, ComponentIndex meta, (int Type, string Key) key, CancellationToken ct)
    {
        switch (key.Type)
        {
            case ComponentType.Entity:
                return meta.EntitiesByName.Values.FirstOrDefault(e => string.Equals(e.LogicalName, key.Key, StringComparison.OrdinalIgnoreCase))?.MetadataId;
            case ComponentType.Attribute:
            {
                var dot = key.Key.IndexOf('.', StringComparison.Ordinal);
                if (dot <= 0) return null;
                var (table, column) = (key.Key[..dot], key.Key[(dot + 1)..]);
                var entity = meta.EntitiesByName.Values.FirstOrDefault(e => string.Equals(e.LogicalName, table, StringComparison.OrdinalIgnoreCase));
                return entity?.Attributes?.FirstOrDefault(a => string.Equals(a.LogicalName, column, StringComparison.OrdinalIgnoreCase))?.MetadataId;
            }
            case ComponentType.EntityRelationship:
                return meta.OneToMany.Values.FirstOrDefault(r => string.Equals(r.SchemaName, key.Key, StringComparison.OrdinalIgnoreCase))?.MetadataId
                       ?? meta.ManyToMany.Values.FirstOrDefault(r => string.Equals(r.SchemaName, key.Key, StringComparison.OrdinalIgnoreCase))?.MetadataId;
            case ComponentType.OptionSet:
                return meta.OptionSets.Values.FirstOrDefault(o => string.Equals(o.Name, key.Key, StringComparison.OrdinalIgnoreCase))?.MetadataId;
        }
        if (ComponentType.TableOf(key.Type) is not { } table2) return null;
        if (Guid.TryParse(key.Key, out var id)) return id;
        if (!NameColumns.TryGetValue(key.Type, out var column2)) return null;
        var d = s.Dialect;
        await using var cmd = s.Command(d.Limit(
            $"SELECT {d.Quote(table2 + "id")} FROM {s.DataTable(table2)} WHERE LOWER({d.Quote(column2)}) = @key", "1"));
        cmd.AddParameter("@key", DbType.String, key.Key.ToLowerInvariant(), -1);
        return await cmd.ExecuteScalarAsync(ct) as Guid?;
    }
}

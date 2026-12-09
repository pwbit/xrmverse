using System.Text;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Tests.Apps;

/// <summary>X.17c: the offline rule R6 applies the same rule as the server, with what the server records in <c>app.lock</c> (the excused components and the organization facts).</summary>
public class AppFolderVerifierTests
{
    private static readonly Guid OrganizationId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static AppDefinition Tracker() =>
        AppYaml.Read(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-definitions", "project-tracker.yaml")).ReplaceLineEndings("\n"));

    private static SourceFiles Edit(SourceFiles files, string path, Func<string, string> change)
    {
        var result = new SourceFiles();
        foreach (var (p, bytes) in files)
            result.Add(p, p == path ? new UTF8Encoding(false).GetBytes(change(Encoding.UTF8.GetString(bytes).TrimStart('﻿'))) : bytes);
        return result;
    }

    /// <summary>The tracker exported with a main form the describer cannot hold (an event handler): the describer keeps it.</summary>
    private static SourceFiles ExportWithKeptForm()
    {
        var built = AppSolutionBuilder.Folder(Tracker());
        var path = built.Keys.Single(p => p.StartsWith("Entities/ac_project/FormXml/main/", StringComparison.Ordinal));
        return Edit(built, path, xml => xml.Replace("<form>", """
            <form><events><event name="onload" application="false" active="false"><Handlers><Handler functionName="acme.onLoad" libraryName="ac_/main.js" handlerUniqueId="{0c3d5e0a-1111-4a2b-9c3d-000000000001}" enabled="true" parameters="" passExecutionContext="true" /></Handlers></event></events>
            """.Trim()));
    }

    private static (AppDefinition Definition, AppLock Lock) ServerSide(SourceFiles export)
    {
        var org = new OrgSnapshot(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase), [], new OrgSolution("ProjectTracker", false, export));
        var description = AppDescriber.Describe(export, org);
        var definition = AppYaml.Read(AppYamlWriter.Write(description.Definition));
        var excused = description.Kept.Select(k => k.Component).Concat(description.Rewritten).ToList();
        return (definition, AppFolderVerifier.Lock("ProjectTracker", "org.example.com", OrganizationId, definition, org, excused, new Dictionary<string, string>()));
    }

    [Fact]
    public void Kept_component_is_listed_without_a_lock_and_excused_with_it()
    {
        var export = ExportWithKeptForm();
        var (definition, lockFile) = ServerSide(export);

        AppFolderVerifier.Verify(definition, export).Should().ContainSingle().Which.Should().StartWith("form:ac_project|main: in the folder, not built from app.yaml");
        lockFile.Excused.Should().Contain("form:ac_project|main");
        AppFolderVerifier.Verify(definition, export, AppLock.Read(lockFile.Write())).Should().BeEmpty();
    }

    [Fact]
    public void Excused_does_not_hide_another_changed_component()
    {
        var export = ExportWithKeptForm();
        var (definition, lockFile) = ServerSide(export);
        var path = export.Keys.Single(p => p.StartsWith("Entities/ac_task/FormXml/main/", StringComparison.Ordinal));
        var changed = Edit(export, path, xml => xml.Replace("<form>", "<form><!-- drift -->"));
        var differences = AppFolderVerifier.Verify(definition, changed, lockFile);
        differences.Should().NotBeEmpty();
        differences.Should().NotContain(d => d.StartsWith("form:ac_project|main", StringComparison.Ordinal));
    }

    private const string Extension = """
        solution:
          name: AcmeAccountExt
          displayName: Acme Account Extension
          version: 1.0.0.0
          publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
        tables:
          - name: account
            existing: true
            columns:
              - { name: ac_segment, type: string, label: Segment }
            forms:
              main:
                tabs:
                  - label: General
                    sections:
                      - { label: Account, columns: 1, fields: [name, ac_segment] }
            views:
              - { name: Acme Accounts, columns: [name, ac_segment], sort: [{ column: name }] }
        roles:
          - name: Acme Account Reader
            privileges:
              account: { read: organization }
        app:
          name: ac_AccountExt
          displayName: Account Extension
          roles: [Acme Account Reader, Salesperson]
          navigation:
            - area: Accounts
              groups:
                - group: Customers
                  items: [account]
        """;

    private static OrgSnapshot AccountOrg(SourceFiles? export = null) =>
        new(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase)
            {
                ["account"] = new("account", "Account", "Account", "Accounts", null, "UserOwned", "accountid", "name", "accounts", false,
                    new Dictionary<string, OrgColumn>(StringComparer.OrdinalIgnoreCase) { ["name"] = new("name", "Name", "String", []), ["telephone1"] = new("telephone1", "Telephone1", "String", []) },
                    [], []),
            },
            [new OrgRole(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Salesperson")],
            new OrgSolution("AcmeAccountExt", false, export));

    [Fact]
    public void Existing_table_resolves_from_the_lock_and_cannot_without_it()
    {
        var definition = AppYaml.Read(Extension);
        var folder = AppSolutionBuilder.Folder(AppResolver.Resolve(definition, AccountOrg()));
        var lockFile = AppFolderVerifier.Lock("AcmeAccountExt", "org.example.com", OrganizationId, definition, AccountOrg(folder), [], new Dictionary<string, string>());

        Assert.Throws<AppDefinitionException>(() => AppFolderVerifier.Verify(definition, folder));
        AppFolderVerifier.Verify(definition, folder, AppLock.Read(lockFile.Write())).Should().BeEmpty();

        var changed = Edit(folder, folder.Keys.Single(p => p.StartsWith("Entities/Account/FormXml/", StringComparison.Ordinal)), xml => xml.Replace("<form>", "<form><!-- drift -->"));
        AppFolderVerifier.Verify(definition, changed, AppLock.Read(lockFile.Write())).Should().NotBeEmpty();
    }

    [Fact]
    public void Self_contained_definition_does_not_record_the_organization()
    {
        var definition = Tracker();
        var org = new OrgSnapshot(new Dictionary<string, OrgTable>(StringComparer.OrdinalIgnoreCase), [], null);
        var lockFile = AppFolderVerifier.Lock("ProjectTracker", "o", OrganizationId, definition, org, [], new Dictionary<string, string>());
        lockFile.Snapshot.Should().BeNull();
        lockFile.Write().Should().NotContain("snapshot");
    }

    [Fact]
    public void Lock_with_excused_and_snapshot_round_trips_and_an_older_lock_still_reads()
    {
        var definition = AppYaml.Read(Extension);
        var lockFile = AppFolderVerifier.Lock("AcmeAccountExt", "org.example.com", OrganizationId, definition, AccountOrg(), ["form:b|main", "column:a.x"], new Dictionary<string, string> { ["role:r"] = "sha256:1" });
        var text = lockFile.Write();
        var read = AppLock.Read(text);
        read.Excused.Should().Equal("column:a.x", "form:b|main");
        read.Snapshot!.Tables["ACCOUNT"].Columns["NAME"].Type.Should().Be("String");
        read.Snapshot.Roles.Should().ContainSingle().Which.Name.Should().Be("Salesperson");
        read.Write().Should().Be(text);

        var older = AppLock.Read("{\n  \"components\": {},\n  \"organization\": \"o\",\n  \"organizationId\": \"44444444-4444-4444-4444-444444444444\",\n  \"solution\": \"S\",\n  \"version\": 1\n}\n");
        older.Excused.Should().BeNull();
        older.Snapshot.Should().BeNull();
    }
}

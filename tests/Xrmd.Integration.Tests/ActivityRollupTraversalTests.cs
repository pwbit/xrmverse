using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.ActivityRollup;
using Xrmd.Integration.Tests.Postgres;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>
/// X.19a task 3: <see cref="RollupTraversal.WalkAsync"/> walks the resolved paths of a profile with the caller's read security on every
/// step, follows only the named relationships, counts a record reached twice once (visited set), skips unreadable records and what lies
/// behind them, and stops at <c>maxRelatedRecords</c> with <see cref="TraversalResult.LimitReached"/>.
/// </summary>
[Collection("xrmd")]
public sealed class ActivityRollupTraversalTests(XrmdFixture fx) : ActivityRollupTraversalTestsBase(fx);

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class ActivityRollupTraversalPostgresTests(PostgresFixture fx) : ActivityRollupTraversalTestsBase(fx), IClassFixture<PostgresFixture>;

public abstract class ActivityRollupTraversalTestsBase(XrmdFixture fx)
{
    private readonly string _tag = "art" + Guid.NewGuid().ToString("N")[..8];

    private IServiceProvider Services => fx.App.Services;
    private OrganizationService Admin => ServiceFor(fx, fx.AdminObjectId);

    // ---- the seeded relationships, resolved as ActivityRollupProfiles resolves them ----------------------------------------------

    /// <summary>account 1:N contact through <c>parentcustomerid</c>, walked down.</summary>
    private static readonly ResolvedEdge AccountToContacts = new("contact_customer_accounts", "account", "contact", "accountid", "parentcustomerid");

    /// <summary>The same relationship walked up, from a contact to its parent account.</summary>
    private static readonly ResolvedEdge ContactToAccount = new("contact_customer_accounts", "contact", "account", "parentcustomerid", "accountid");

    /// <summary>contact 1:N contact through <c>parentcustomerid</c>, walked down.</summary>
    private static readonly ResolvedEdge ContactToContacts = new("contact_customer_contacts", "contact", "contact", "contactid", "parentcustomerid");

    /// <summary>The same relationship walked up, from a contact to its parent contact.</summary>
    private static readonly ResolvedEdge ContactToParentContact = new("contact_customer_contacts", "contact", "contact", "parentcustomerid", "contactid");

    /// <summary>account 1:N account through <c>parentaccountid</c>, walked down.</summary>
    private static readonly ResolvedEdge AccountToChildren = new("account_parent_account", "account", "account", "accountid", "parentaccountid");

    /// <summary>The same relationship walked up, from an account to its parent.</summary>
    private static readonly ResolvedEdge AccountToParent = new("account_parent_account", "account", "account", "parentaccountid", "accountid");

    private static IReadOnlyList<IReadOnlyList<ResolvedEdge>> Paths(params ResolvedEdge[][] paths) => paths;

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private async Task<Caller> AdminCallerAsync()
    {
        var me = (WhoAmIResponse)await Admin.ExecuteAsync(new WhoAmIRequest());
        return new Caller(me.UserId, me.BusinessUnitId);
    }

    private async Task<TraversalResult> WalkAsync(Caller caller, string rootTable, Guid rootId,
        IReadOnlyList<IReadOnlyList<ResolvedEdge>> paths, int maxRelatedRecords = 500)
    {
        await using var scope = Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
        await using var conn = await Services.GetRequiredService<IDbConnectionFactory>().OpenAsync(default);
        return await RollupTraversal.WalkAsync(core, new DataSession(conn, null), caller, rootTable, rootId, paths, maxRelatedRecords, default);
    }

    private async Task<TraversalResult> WalkAsAdminAsync(string rootTable, Guid rootId, IReadOnlyList<IReadOnlyList<ResolvedEdge>> paths,
        int maxRelatedRecords = 500) => await WalkAsync(await AdminCallerAsync(), rootTable, rootId, paths, maxRelatedRecords);

    private Task<Guid> AccountAsync(Guid? parent = null, Guid? owner = null, Guid? id = null)
    {
        var account = new Entity("account") { ["name"] = $"{_tag} account" };
        if (id is { } given) account.Id = given;
        if (parent is { } p) account["parentaccountid"] = new EntityReference("account", p);
        if (owner is { } o) account["ownerid"] = new EntityReference("systemuser", o);
        return Admin.CreateAsync(account);
    }

    private Task<Guid> ContactAsync(EntityReference? parent = null, Guid? owner = null)
    {
        var contact = new Entity("contact") { ["firstname"] = "Rollup", ["lastname"] = _tag };
        if (parent is not null) contact["parentcustomerid"] = parent;
        if (owner is { } o) contact["ownerid"] = new EntityReference("systemuser", o);
        return Admin.CreateAsync(contact);
    }

    private static EntityReference Account(Guid id) => new("account", id);

    private static EntityReference Contact(Guid id) => new("contact", id);

    private static IReadOnlyCollection<Guid> Reached(TraversalResult result, string table) =>
        result.RecordsByTable.TryGetValue(table, out var ids) ? ids : [];

    // ---- tests ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Related_reaches_one_hop_only()
    {
        var root = await AccountAsync();
        var c1 = await ContactAsync(Account(root));
        var c2 = await ContactAsync(Account(root));
        await ContactAsync(Contact(c1)); // a grandchild: two hops away

        var result = await WalkAsAdminAsync("account", root, Paths([AccountToContacts]));

        Reached(result, "contact").Should().BeEquivalentTo([c1, c2]);
        result.RecordsByTable.Keys.Should().BeEquivalentTo(["contact"]);
        result.RelatedRecords.Should().Be(2);
        result.LimitReached.Should().BeFalse();
    }

    [Fact]
    public async Task Extended_reaches_configured_two_hops()
    {
        var root = await AccountAsync();
        var c1 = await ContactAsync(Account(root));
        var c2 = await ContactAsync(Account(root));
        var c3 = await ContactAsync(Contact(c1));
        await ContactAsync(Contact(c3)); // three hops away: beyond the path

        var result = await WalkAsAdminAsync("account", root, Paths([AccountToContacts, ContactToContacts]));

        Reached(result, "contact").Should().BeEquivalentTo([c1, c2, c3]);
        result.RelatedRecords.Should().Be(3);
        result.LimitReached.Should().BeFalse();
    }

    [Fact]
    public async Task Unconfigured_relationship_not_followed()
    {
        var root = await AccountAsync();
        var c1 = await ContactAsync(Account(root));
        await AccountAsync(parent: root); // a child account: account_parent_account is not in the profile

        var result = await WalkAsAdminAsync("account", root, Paths([AccountToContacts]));

        result.RecordsByTable.Keys.Should().BeEquivalentTo(["contact"]);
        Reached(result, "contact").Should().BeEquivalentTo([c1]);
        Reached(result, "account").Should().BeEmpty();
        result.RelatedRecords.Should().Be(1);
    }

    [Fact]
    public async Task Cycle_and_double_path_give_one_row()
    {
        // RF1: account -> contact -> account comes back to the root, account -> child -> parent too, and two paths reach the same
        // contact and the same child account. Each record is reached once; the root is visited, never related.
        var root = await AccountAsync();
        var c1 = await ContactAsync(Account(root));
        var child = await AccountAsync(parent: root);

        var result = await WalkAsAdminAsync("account", root, Paths(
            [AccountToContacts],
            [AccountToContacts, ContactToAccount],
            [AccountToChildren, AccountToParent],
            [AccountToChildren]));

        Reached(result, "contact").Should().Equal(c1);
        Reached(result, "account").Should().Equal(child);
        result.RelatedRecords.Should().Be(2);
        result.LimitReached.Should().BeFalse();
    }

    [Fact]
    public async Task Paths_sharing_a_prefix_both_continue()
    {
        // The visited set counts a record once, yet a second path through an already reached record still walks on from it.
        var root = await AccountAsync();
        var c1 = await ContactAsync(Account(root));
        var grandchild = await ContactAsync(Contact(c1));

        var result = await WalkAsAdminAsync("account", root, Paths([AccountToContacts], [AccountToContacts, ContactToContacts]));

        Reached(result, "contact").Should().BeEquivalentTo([c1, grandchild]);
        result.RelatedRecords.Should().Be(2);
    }

    [Fact]
    public async Task Unreadable_intermediate_hides_its_activities()
    {
        // RF3: a Basic User (user-level read) reaches what it owns. The contact owned by the admin is not reached, and neither is the
        // contact behind it, although the user owns that one: rollup follows records the caller can read.
        var unit = await RootBusinessUnitAsync(fx);
        var oid = Guid.NewGuid();
        var userId = await CreateUserAsync(fx, unit, oid);
        await GrantAsync(fx, userId, team: false, ("prvReadAccount", DepthMask.Basic), ("prvReadContact", DepthMask.Basic));
        var caller = new Caller(userId, unit);

        var root = await AccountAsync(owner: userId);
        var readable = await ContactAsync(Account(root), owner: userId);
        var hidden = await ContactAsync(Account(root));
        var behindHidden = await ContactAsync(Contact(hidden), owner: userId);
        var paths = Paths([AccountToContacts, ContactToContacts]);

        var asUser = await WalkAsync(caller, "account", root, paths);
        Reached(asUser, "contact").Should().BeEquivalentTo([readable]);
        asUser.RelatedRecords.Should().Be(1);

        var asAdmin = await WalkAsAdminAsync("account", root, paths);
        Reached(asAdmin, "contact").Should().BeEquivalentTo([readable, hidden, behindHidden]);
    }

    [Fact]
    public async Task Table_without_read_privilege_is_not_reached()
    {
        // A caller without any read privilege on a table of the path reaches nothing there: no fault, no count.
        var unit = await RootBusinessUnitAsync(fx);
        var userId = await CreateUserAsync(fx, unit);
        await GrantAsync(fx, userId, team: false, ("prvReadAccount", DepthMask.Basic));
        var root = await AccountAsync(owner: userId);
        await ContactAsync(Account(root), owner: userId);

        var result = await WalkAsync(new Caller(userId, unit), "account", root, Paths([AccountToContacts]));

        result.RecordsByTable.Should().BeEmpty();
        result.RelatedRecords.Should().Be(0);
    }

    [Fact]
    public async Task Polymorphic_lookup_follows_only_named_relationship()
    {
        // RF4: parentcustomerid points to an account or a contact; each target is its own relationship. An account and a contact
        // share one id, so only the lookup's target table tells them apart.
        var shared = Guid.NewGuid();
        await AccountAsync(id: shared);
        var sameIdContact = await Admin.CreateAsync(new Entity("contact", shared) { ["firstname"] = "Same", ["lastname"] = _tag });
        sameIdContact.Should().Be(shared);
        var underAccount = await ContactAsync(Account(shared));
        var underContact = await ContactAsync(Contact(shared));

        Reached(await WalkAsAdminAsync("account", shared, Paths([AccountToContacts])), "contact").Should().BeEquivalentTo([underAccount]);
        Reached(await WalkAsAdminAsync("contact", shared, Paths([ContactToContacts])), "contact").Should().BeEquivalentTo([underContact]);

        // Up the lookup: a contact under the account reaches the account through the account relationship only.
        (await WalkAsAdminAsync("contact", underAccount, Paths([ContactToParentContact]))).RecordsByTable.Should().BeEmpty();
        Reached(await WalkAsAdminAsync("contact", underAccount, Paths([ContactToAccount])), "account").Should().Equal(shared);
        (await WalkAsAdminAsync("contact", underContact, Paths([ContactToAccount]))).RecordsByTable.Should().BeEmpty();
        Reached(await WalkAsAdminAsync("contact", underContact, Paths([ContactToParentContact])), "contact").Should().Equal(shared);
    }

    [Fact]
    public async Task Limit_reached_is_reported()
    {
        // RF5: three contacts, room for two: two are reached, the limit is reported, and the walk adds nothing more on any path.
        var root = await AccountAsync();
        var contacts = new[] { await ContactAsync(Account(root)), await ContactAsync(Account(root)), await ContactAsync(Account(root)) };
        await AccountAsync(parent: root);

        var limited = await WalkAsAdminAsync("account", root, Paths([AccountToContacts], [AccountToChildren]), maxRelatedRecords: 2);
        limited.LimitReached.Should().BeTrue();
        limited.RelatedRecords.Should().Be(2);
        Reached(limited, "contact").Should().HaveCount(2).And.BeSubsetOf(contacts);
        Reached(limited, "account").Should().BeEmpty();

        // Exactly enough room is not a limit.
        var exact = await WalkAsAdminAsync("account", root, Paths([AccountToContacts]), maxRelatedRecords: 3);
        exact.LimitReached.Should().BeFalse();
        exact.RelatedRecords.Should().Be(3);
    }

    [Fact]
    public async Task ToOne_reaches_parent()
    {
        var parent = await AccountAsync();
        var child = await AccountAsync(parent: parent);
        var grandchild = await AccountAsync(parent: child);

        var one = await WalkAsAdminAsync("account", grandchild, Paths([AccountToParent]));
        Reached(one, "account").Should().Equal(child);
        one.RelatedRecords.Should().Be(1);

        Reached(await WalkAsAdminAsync("account", grandchild, Paths([AccountToParent, AccountToParent])), "account")
            .Should().BeEquivalentTo([child, parent]);

        // A null lookup reaches nothing.
        (await WalkAsAdminAsync("account", parent, Paths([AccountToParent]))).RecordsByTable.Should().BeEmpty();
    }

    [Fact]
    public async Task ToOne_unreadable_parent_is_not_reached()
    {
        // X.19a final review m2: up a lookup, the parent is read with the caller's security too. A Basic User owns the child account;
        // its parent is the admin's, which the user cannot read, so the walk reaches nothing.
        var unit = await RootBusinessUnitAsync(fx);
        var userId = await CreateUserAsync(fx, unit);
        await GrantAsync(fx, userId, team: false, ("prvReadAccount", DepthMask.Basic));
        var parent = await AccountAsync();
        var child = await AccountAsync(parent: parent, owner: userId);

        var asUser = await WalkAsync(new Caller(userId, unit), "account", child, Paths([AccountToParent]));
        asUser.RecordsByTable.Should().BeEmpty();
        asUser.RelatedRecords.Should().Be(0);

        Reached(await WalkAsAdminAsync("account", child, Paths([AccountToParent])), "account").Should().Equal(parent);
    }
}

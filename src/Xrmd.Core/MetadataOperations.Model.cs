using System.Data.Common;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Security;
using Xrmd.Solution;
using Xrmd.Solution.Layers;

namespace Xrmd.Core;

/// <summary>
/// The metadata messages, answered outside the plug-in pipeline (as RetrieveEntity): no step runs, so the metadata
/// writes of a session always come before its <c>data.*</c> writes.
/// <list type="bullet">
/// <item>Writes: CreateEntity, CreateAttribute, CreateOneToMany, CreateManyToMany, CreateCustomerRelationships, CreateOptionSet, UpdateEntity,
/// UpdateAttribute, UpdateOptionSet, InsertOptionValue, UpdateOptionValue, DeleteEntity, DeleteAttribute, DeleteRelationship,
/// DeleteOptionSet. Each requires its privilege (<see cref="PrivilegeNames.Metadata"/>; 403 PrivilegeDenied) and runs in
/// a transaction of its own, unless the caller hands it a <see cref="DataSession"/>. A created component is recorded in the
/// <c>Default</c> solution and, with <c>SolutionUniqueName</c>, in that solution too (404 when it does not exist); an
/// updated one (Update*, InsertOptionValue) is added to the <c>SolutionUniqueName</c> solution when one is given; a deleted
/// one leaves every solution (<see cref="SolutionComponentTracker"/>, after the metadata writes); DeleteEntity also deletes
/// the entity's views (<c>savedquery</c>) and forms (<c>systemform</c>), as Dataverse does. Of a system component
/// (an attribute of a seeded entity, or a system attribute of any entity) a caller that is not unrestricted (SYSTEM,
/// System Administrator) may change only the labels (and option colours, UpdateOptionValue included): another change
/// (RequiredLevel, MaxLength, a new option, InsertOptionValue) is 403 PrivilegeDenied. UpdateEntity and UpdateAttribute refuse (400 naming it) every changed
/// property the store does not apply, and CreateEntity what xrmverse does not model (<see cref="MetadataRequestRules"/>); a system entity or attribute is never deleted
/// (403, the store's rule). A many-to-many or one-to-many relationship cannot take the name of a security relationship
/// (400), nor an entity a reserved EntitySetName (400, <see cref="LogicalNameValidator.ReservedEntitySetNames"/>).</item>
/// <item>AddSolutionComponent and RemoveSolutionComponent (<see cref="SolutionComponentMessages"/>), which require
/// <c>prvWriteSolution</c>. Like the other writes, they cannot be executed from a plug-in (400).</item>
/// <item>PublishXml and PublishAllXml: no-ops (metadata is live once committed) that reload the metadata cache; they
/// require <c>prvPublishCustomization</c>.</item>
/// <item>Reads, for every organization member: RetrieveRelationship, RetrieveOptionSet, RetrieveAllOptionSets,
/// RetrieveAllEntities, answered by <see cref="MetadataReads"/> on the model (S.2e3c3b2b2: the organization service and the core
/// send them there directly; the SDK member still answers them for its own callers).</item>
/// </list>
/// <para>
/// A partial class in four parts. This part names no SDK type and holds the model entry
/// (<see cref="ExecuteAsync(Request, Caller, DataSession?, CancellationToken)"/>), which takes every write message: the thirteen of
/// CreateEntity to DeleteOptionSet (S.2f6d1, Decision 3), PublishXml, PublishAllXml, AddSolutionComponent, RemoveSolutionComponent
/// (S.2f6c5b1, Decision 3), InsertOptionValue and UpdateOptionValue (S.2f6c5b2, Decision 3). <c>MetadataOperations.Writes.cs</c> holds the
/// body of the thirteen and <c>MetadataOperations.OptionValues.cs</c> that of the two option value messages, both SDK-free;
/// <c>Xrmd.Sdk.Adapters/Core/Sdk/MetadataOperations.Sdk.cs</c> (in the SDK adapters since S.2i3c3, Decision 2) is the SDK member, an edge
/// that reads a write in, answers it through the model entry and returns today's typed response, and answers the reads itself (S.2f6d1,
/// Decision 5).
/// </para>
/// </summary>
public sealed partial class MetadataOperations(IMetadataStore store, IDbConnectionFactory factory, SecurityGuard guard,
    SolutionComponentTracker tracker, PublisherPrefixRule prefixes)
{
    /// <summary>First value of an option added without one (the default publisher's option value prefix, 10000).</summary>
    private const int FirstOptionValue = 100_000_000;

    private const string EntityDefinitions = "EntityDefinitions";
    private const string Attributes = "Attributes";
    private const string RelationshipDefinitions = "RelationshipDefinitions";
    private const string GlobalOptionSetDefinitions = "GlobalOptionSetDefinitions";

    /// <summary>The write messages with the privilege each requires and the component kind named in a PrivilegeDenied fault
    /// (InsertOptionValue, UpdateOptionValue: the global option set's; on a local option set they require <c>prvWriteAttribute</c>).</summary>
    private static readonly Dictionary<string, (string Privilege, string Kind)> WriteMessages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CreateEntity"] = (PrivilegeNames.CreateEntity, EntityDefinitions),
        ["CreateAttribute"] = (PrivilegeNames.CreateAttribute, Attributes),
        ["CreateOneToMany"] = (PrivilegeNames.CreateRelationship, RelationshipDefinitions),
        ["CreateManyToMany"] = (PrivilegeNames.CreateRelationship, RelationshipDefinitions),
        ["CreateCustomerRelationships"] = (PrivilegeNames.CreateRelationship, RelationshipDefinitions),
        ["CreateOptionSet"] = (PrivilegeNames.CreateOptionSet, GlobalOptionSetDefinitions),
        ["UpdateEntity"] = (PrivilegeNames.WriteEntity, EntityDefinitions),
        ["UpdateAttribute"] = (PrivilegeNames.WriteAttribute, Attributes),
        ["UpdateOptionSet"] = (PrivilegeNames.WriteOptionSet, GlobalOptionSetDefinitions),
        ["InsertOptionValue"] = (PrivilegeNames.WriteOptionSet, GlobalOptionSetDefinitions),
        ["UpdateOptionValue"] = (PrivilegeNames.WriteOptionSet, GlobalOptionSetDefinitions),
        ["DeleteEntity"] = (PrivilegeNames.DeleteEntity, EntityDefinitions),
        ["DeleteAttribute"] = (PrivilegeNames.DeleteAttribute, Attributes),
        ["DeleteRelationship"] = (PrivilegeNames.DeleteRelationship, RelationshipDefinitions),
        ["DeleteOptionSet"] = (PrivilegeNames.DeleteOptionSet, GlobalOptionSetDefinitions),
        ["PublishXml"] = (PrivilegeNames.PublishCustomization, "Customization"),
        ["PublishAllXml"] = (PrivilegeNames.PublishCustomization, "Customization"),
        ["AddSolutionComponent"] = (SolutionComponentMessages.Privilege, SolutionComponentMessages.Entity),
        ["RemoveSolutionComponent"] = (SolutionComponentMessages.Privilege, SolutionComponentMessages.Entity),
    };

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal IMetadataStore Store => store;

    private SolutionComponentTracker Tracker => tracker;

    private PublisherPrefixRule Prefixes => prefixes;

    /// <summary>
    /// The reads of <see cref="MetadataReads.Messages"/> counted as metadata messages (the SDK member answers them): all but
    /// RetrieveEntity and RetrieveAttribute, which are not (a change set runs them, as before).
    /// Internal for its SDK half (S.2i3a, Decision 3).
    /// </summary>
    internal static readonly HashSet<string> ReadMessages = new(
        MetadataReads.Messages.Where(m => m is not ("RetrieveEntity" or "RetrieveAttribute")), StringComparer.OrdinalIgnoreCase);

    /// <summary>The metadata messages (writes, publish and reads).</summary>
    public static IEnumerable<string> Messages => WriteMessages.Keys.Concat(ReadMessages);

    /// <summary>True for a message of <see cref="Messages"/> (ignoring case).</summary>
    public static bool IsMetadataMessage(string? messageName) =>
        messageName is not null && (WriteMessages.ContainsKey(messageName) || ReadMessages.Contains(messageName));

    /// <summary>True for a metadata message that is not a read (writes, PublishXml, PublishAllXml).</summary>
    public static bool IsWriteMessage(string? messageName) => messageName is not null && WriteMessages.ContainsKey(messageName);

    /// <summary>
    /// True for a message the model entry takes: every write message (<see cref="IsWriteMessage"/>), ignoring case as the metadata messages
    /// are compared (S.2f6c5b1, Decision 3; S.2f6c5b2, Decision 3; S.2f6d1, Decision 3).
    /// </summary>
    public static bool IsModelMessage(string? messageName) => IsWriteMessage(messageName);

    /// <summary>
    /// Runs the write message <paramref name="request"/> for <paramref name="caller"/> on the model request: CreateEntity, CreateAttribute,
    /// CreateOneToMany, CreateManyToMany, CreateCustomerRelationships, CreateOptionSet, UpdateEntity, UpdateAttribute, UpdateOptionSet,
    /// DeleteEntity, DeleteAttribute, DeleteRelationship and DeleteOptionSet (S.2f6d1, Decision 3), PublishXml, PublishAllXml,
    /// AddSolutionComponent, RemoveSolutionComponent (S.2f6c5b1, Decision 3), InsertOptionValue and UpdateOptionValue (S.2f6c5b2,
    /// Decision 3), as the SDK member ran them: the writes in <paramref name="session"/> when given (its owner commits and reports the
    /// outcome; publishing is then a no-op) and in a transaction of their own otherwise; publishing reloads the metadata cache when no
    /// session is given. Without a session, unknown components are 404 ObjectDoesNotExist and existing ones (on create) 412
    /// DuplicateRecord, checked against the published metadata; in a session the store checks them against the session's own view
    /// (unknown components are 400).
    /// <para>
    /// The response is named as the canonical message. Its results, in this order: CreateEntity <c>EntityId</c>, <c>AttributeId</c>;
    /// CreateAttribute <c>AttributeId</c>; CreateOneToMany <c>RelationshipId</c>, <c>AttributeId</c>; CreateManyToMany
    /// <c>ManyToManyRelationshipId</c>; CreateCustomerRelationships <c>AttributeId</c>, <c>RelationshipIds</c> (a <see cref="Guid"/> array);
    /// CreateOptionSet <c>OptionSetId</c> (each id a <see cref="Guid"/>); the component messages <c>id</c>, the <c>solutioncomponentid</c>;
    /// InsertOptionValue <c>NewOptionValue</c> (an <see cref="int"/>); the other messages none. The definitions are model values
    /// (<see cref="TableDefinition"/>, <see cref="ColumnDefinition"/>, <see cref="OneToManyRelationship"/>, <see cref="ManyToManyRelationship"/>,
    /// <see cref="ChoiceSetBase"/>, a <see cref="OneToManyRelationship"/> array); a fault names the SDK type the SDK member named
    /// (S.2f6d1, Decision 4). InsertOptionValue and UpdateOptionValue on a column's own choice (no non-empty <c>OptionSetName</c>) require
    /// <c>prvWriteAttribute</c> instead of <c>prvWriteOptionSet</c>; their <c>Label</c> and <c>Description</c> are <see cref="LabelSet"/>s.
    /// </para>
    /// </summary>
    /// <exception cref="XrmdFaultException">403 PrivilegeDenied; 400 for a missing or invalid parameter, a component that cannot be
    /// deleted, a managed solution or a removal from <c>Default</c>; 404 for an unknown solution or component; 412 for an existing
    /// component or an option value already used.</exception>
    /// <exception cref="InvalidOperationException">A session without a transaction.</exception>
    /// <exception cref="NotSupportedException">Any other message.</exception>
    public async Task<Response> ExecuteAsync(Request request, Caller caller, DataSession? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        if (!IsModelMessage(request.Name))
            throw new NotSupportedException(
                $"Request '{request.Name}' is not a metadata message the model entry takes yet: use the SDK member (S.2f6c5b1, Decision 3).");
        var demand = WriteMessages[request.Name!];
        if (session is { Transaction: null })
            throw new InvalidOperationException("Metadata writes need a transaction: the session has none.");

        var message = Canonical(request.Name!);
        if (message is "InsertOptionValue" or "UpdateOptionValue")
        {
            // The SDK member's run of the two option value messages, on the model (S.2f6c5b2, Decision 3).
            if (!IsGlobalTarget(request)) demand = (PrivilegeNames.WriteAttribute, Attributes);
            await guard.DemandPrivilegeAsync(caller, demand.Privilege, demand.Kind, ct);
            var unrestricted = await guard.IsAdministratorAsync(caller, ct);
            var write = new OptionValueWrite(this, request, message, Checked: session is null, Unrestricted: unrestricted,
                Internal: caller == Caller.Internal, Bypass: ManagedProperties.Bypassed(caller));
            if (session is not null) return await write.RunAsync(session, ct);
            return await InOwnSessionAsync(write.RunAsync, ct);
        }
        await guard.DemandPrivilegeAsync(caller, demand.Privilege, demand.Kind, ct);
        if (message is "PublishXml" or "PublishAllXml")
        {
            // Committed metadata is already live: publishing only reloads the cache (not from inside a session).
            if (session is null) await store.LoadAsync(ct);
            return new Response { Name = message };
        }

        if (message is "AddSolutionComponent" or "RemoveSolutionComponent")
        {
            // Awaited as the SDK member awaited it before these names moved here (S.2f6c5b1, Decision 3).
            await guard.IsAdministratorAsync(caller, ct);
            var components = new SolutionComponentMessages(store, tracker);
            if (session is not null) return await components.ExecuteAsync(request, session, ct);
            return await InOwnSessionAsync((own, token) => components.ExecuteAsync(request, own, token), ct);
        }

        // The thirteen writes, with the SDK member's checks in its order (S.2f6d1, Decision 3).
        // A Customer column is an attribute as well as two relationships.
        if (message == CustomerColumns.CreateMessage) await guard.DemandPrivilegeAsync(caller, PrivilegeNames.CreateAttribute, Attributes, ct);

        // The UpdateAttribute unsecure demand, as the SDK member ran it (S.2f6d1, Decision 3).
        if (message == "UpdateAttribute" && request.Parameters.TryGetValue("Attribute", out var changed)
            && changed is ColumnDefinition { IsSecured: false, LogicalName: { } changedName }
            && request.Parameters.TryGetValue("EntityName", out var owner) && owner is string ownerName
            && store.GetTable(ownerName)?.Attributes?.FirstOrDefault(a => a.LogicalName == changedName) is { IsSecured: true })
            await guard.DemandUnsecureAsync(caller, ownerName, changedName, ct);

        var metadataWrite = new Write(this, request, message, Checked: session is null, Unrestricted: await guard.IsAdministratorAsync(caller, ct),
            Internal: caller == Caller.Internal, Bypass: ManagedProperties.Bypassed(caller));
        if (session is not null) return await metadataWrite.RunAsync(session, ct);
        return await InOwnSessionAsync(metadataWrite.RunAsync, ct);
    }

    /// <summary>Internal for its SDK half (S.2i3a, Decision 3).</summary>
    internal static string Canonical(string name) => WriteMessages.Keys.First(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Runs a metadata create of a front end that writes through the store itself (the Web API's <c>POST EntityDefinitions</c>,
    /// whose body carries attributes the SDK message does not take) in a transaction of its own, and records the created
    /// component in <c>Default</c> and in <paramref name="solutionUniqueName"/> (404 when it does not exist) in the same
    /// transaction, after the metadata writes. The caller has checked the privileges.
    /// </summary>
    /// <param name="write">The store write.</param>
    /// <param name="componentType">The created component's type.</param>
    /// <param name="objectId">The created component's id.</param>
    /// <param name="solutionUniqueName">The solution to record it in too; null for <c>Default</c> only.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="addedTo">For a new column: the table it is added to and how a refusal names the column. Refused (400)
    /// when a managed solution delivers the table with <c>IsCustomizable</c> false (plan 2.6, ruling M13).</param>
    public Task CreateTrackedAsync(Func<DataSession, CancellationToken, Task> write, int componentType, Guid objectId,
        string? solutionUniqueName, CancellationToken ct, (string Table, string Component)? addedTo = null)
    {
        ArgumentNullException.ThrowIfNull(write);
        return InOwnSessionAsync(async (session, token) =>
        {
            // A front end's create: never a layer operation.
            if (addedTo is { } added && store.GetTable(added.Table) is { MetadataId: { } tableId }
                && await ManagedProperties.StateAsync(session, ComponentType.Entity, tableId, token) is { Flags.IsCustomizable: false } state)
                throw ManagedProperties.TableNotCustomizable(added.Component, added.Table, state);
            await write(session, token);
            await tracker.TrackAsync(session, componentType, objectId, solutionUniqueName, token);
            return new Response();
        }, ct);
    }

    /// <summary>
    /// Runs <paramref name="write"/> in a session on a connection and transaction of its own, committed when it succeeds and
    /// rolled back otherwise; the outcome is reported to the session (publishing or discarding the metadata changes).
    /// </summary>
    private async Task<T> InOwnSessionAsync<T>(Func<DataSession, CancellationToken, Task<T>> write, CancellationToken ct)
    {
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var session = new DataSession(conn, tx);
        T response;
        try
        {
            response = await write(session, ct);
            // CancellationToken.None: once everything is written, a cancelled caller must not leave the commit half done.
            await tx.CommitAsync(CancellationToken.None);
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                // The transaction is already gone (doomed and rolled back by the server): nothing is committed.
            }
            session.RolledBack();
            throw;
        }
        session.Committed();
        return response;
    }

    private static XrmdFaultException NotFound(string message) => new(ErrorCodes.ObjectDoesNotExist, message, 404);

    /// <summary>400 naming the properties a request changes that the store does not apply (never dropped silently).</summary>
    private static XrmdFaultException Unapplied(string message, string component, IReadOnlyList<string> properties) =>
        XrmdFaultException.InvalidArgument(
            $"{message} cannot change {string.Join(", ", properties)} of {component}: xrmverse does not apply {(properties.Count == 1 ? "this property" : "these properties")}.");

    /// <summary>
    /// 400 for an update in a caller's session of a component created earlier in that session: its definition is not
    /// published, so what the request changes cannot be compared.
    /// </summary>
    private static XrmdFaultException NotPublished(string kind, string? name) =>
        XrmdFaultException.InvalidArgument(
            $"{kind} '{name}' was created in this transaction and cannot be updated before it commits; send the final definition in the create request.");

    private static XrmdFaultException Duplicate(string message) => new(ErrorCodes.DuplicateRecord, message, 412);
}

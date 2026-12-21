# Organization service edge twin pins (S.2i3b3a)

What the organization service's SDK members answer, and what its model door answers for its Upsert, its elastic bulk fan-out and two
runs of one query, written once from the code before the SDK members of `OrganizationService` become a class of their own, and
compared on every later run. These files are **twin pins**: they hold what our own members answer for a fixed corpus. They are not
goldens of a stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `sdk-members.txt` | `OrganizationServiceEdgeTwinTests.Sdk_members_are_todays` (`tests/Xrmd.Integration.Tests/`) | through `OrganizationService` (`async:`): each public asynchronous SDK member once (`CreateAsync` with and without a solution name, `RetrieveAsync`, `UpdateAsync`, `RetrieveMultipleAsync` of a `QueryExpression` and of a `QueryModel`, `UpsertAsync` of a new row and, with `SuppressDuplicateDetection`, of an existing one, `DeleteAsync`); `CreateAsync` with an unknown `SolutionUniqueName` of a `pb_pipe` row and of a web resource; `ExecuteAsync(OrganizationRequest)` of a Create with `SuppressDuplicateDetection`, a Retrieve, an Update, an Upsert of a new and of an existing row, a `CreateMultiple` on `pb_pipe`, a RetrieveMultiple, `CloneAsPatch`, `xrmverse_RetrieveActivityRollup`, an Assign and a Delete; `ExecuteAsync` of a null request (cast to `OrganizationRequest`) and `CreateAsync(null)`; a Create without `Target`; a Retrieve whose `Target` is an `Entity`; a WhoAmI and a Create of a caller whose object id has no `systemuser` row; in a change set, and in a change set of a service holding a migration lock of its own: a Create of the elastic table `new_ed2cosmos`, a Create without `Target`, a `CreateMultiple` without `Targets`, an `ImportSolution` without parameters, a Retrieve whose `Target` is an `Entity` and `CreateAsync(null)`; then, through the `IOrganizationService` of a request scope whose caller is the administrator (`sync:`): `Create`, `Retrieve`, `Update`, `RetrieveMultiple`, `Execute` of an Update, `Associate` and `Disassociate` of a `pb_pipe` row and a `pb_pipeparent` row, an `Associate` of an unknown relationship and `Delete`. After the writes, the stored rows of this class |
| `door.txt` | `OrganizationServiceEdgeTwinTests.Door_answers_are_todays` | through the model door (`OrganizationService.ExecuteAsync(Request)`, `door:`): an Upsert of a new and of an existing `pb_pipe` row (the answer's name and results, and whether the request's mirror holds the answer unread: `n/a` when the request has none), then the caller's Target; with `InPlaceOptionPlugin` steps at stage 40 on Create and Update of `new_ed2cosmos` (each changes `new_choice` in place on one named row), a `CreateMultiple` and an `UpdateMultiple` of three targets whose first two hold one `ChoiceValue` instance, and an `UpdateMultiple` whose third target is a missing row: the answer or the fault, each target's `new_choice` after the call and whether targets 1 and 2 still hold one instance, then the stored rows; a `DeleteMultiple` of two rows by key; `RetrieveRecordsAsync` run twice with one `RecordQuery` |

An answer is `ok`: an SDK response's CLR type, its `ResponseName` and its results by key, and for an `Entity` or `EntityCollection`
result whether it is an instance the caller passed (`the caller's`) or `new`; a returned `Guid`, `Entity` or `EntityCollection` as
it is; `void` for a member that returns nothing. A failure is `fault {status} 0x{code} String "…"` or `exception {type} String "…"`.
Every value is printed with its CLR type name and its invariant text.

## How each test reaches the code

- Both tests call an `OrganizationService` of the administrator built as `TestServices.NewOrganizationService` builds one; the
  change set cases use `TestServices.NewOrganizationServiceInChangeSet`, and the same construction with a `MigrationLock` set on an
  instance of its own (the shared organization is never locked); the change set is begun before the cases and disposed after them.
- The `sync:` cases resolve `IOrganizationService` from a request scope of the host whose HTTP context carries the administrator's
  `oid` claim.
- The rows have fixed ids (`00000000-0000-4000-8000-00000e3b{n:D4}`) and names starting with `e3b `; they, the web resource and the
  registered steps (`PluginTestHelper.ClearAsync`) are removed before and after each test.

## Normalisation

Ids are written by role (`{pipeN}`, `{elasticN}`, `{parent}`, `{component}`, `{admin}`, `{lockrun}`, `{unknownuser}`; the empty id
`{empty}`), any other id as `{idN}` in first-seen order over the file. Dates are `{date}`, version numbers `{rowversion}` and the
session token of an elastic answer `{token}`. Results and attributes are ordered by key; stored rows by their masked text. The same
files pass on SQL Server and on PostgreSQL.

## Cases pinned elsewhere

These cases of the same members are already pinned and are not repeated here:

- WhoAmI, LocalTimeFromUtcTime, UtcTimeFromLocalTime, RetrieveUnpublished, RetrieveFormattedImportJobResults, the access reads, the
  autonumber messages, InitializeFrom, RetrieveAppComponents, RetrieveUserPrivileges and RetrieveEnvironmentVariableSecretValue
  through `ExecuteAsync(OrganizationRequest)`: `core-edge-twin/edge-messages.txt`.
- RetrieveEntity, RetrieveAttribute and RetrieveOptionSet through `ExecuteAsync(OrganizationRequest)`:
  `metadata-read-golden/edge-org-service.txt`.
- An unknown message, `SetState` and `Book` through `ExecuteAsync(OrganizationRequest)`: `pipeline-entry-twin/entries.txt` (`sdk:`).
- A create-only Upsert of an existing row (`UpsertAsync(target, createOnly: true)`): `merge-golden/UpsertCreateOnlyExisting.txt`.
- The singles of the SDK members' elastic bulk fan-out: `org-elastic-golden/bulk.txt`.

No case was left out for want of a helper: every case runs on existing test plug-ins and helpers.

## Facts found while pinning

- `CreateAsync` with an unknown `SolutionUniqueName` creates a row that is no solution component (a `pb_pipe` row); for a web
  resource it is a 404 and nothing is stored.
- `ExecuteAsync(null)` must be cast to `OrganizationRequest`: an uncast `null` names two members today (the SDK member and the model
  door's `ExecuteAsync(Request)`).
- The model door's Upsert answers `unread: n/a`: it builds its own answer.
- In the door's elastic `CreateMultiple`, the stage-40 step's in-place change on target 1 is stored in target 2, written after it,
  and is seen in targets 1 and 2 after the call, which still hold one `ChoiceValue` instance; target 1's row keeps the value it was
  written with. When the third target of an `UpdateMultiple` is a missing row, the answer is that row's 404, and the first two rows
  are stored.

## Measured before the port

On the code these pins were written on: marking every member of `src/Xrmd.Core/Sdk/OrganizationService.Sdk.cs` obsolete gives 6,697
sites, all in `Xrmd.Integration.Tests` (340 files) but two in `src/Xrmd.Core/OrganizationService.cs` (`ReadAnswer`, `DoorBulkTwins`);
removing `IOrganizationService` from the class (the host's registration cast) and adding `<Using Include="Xrmd.Core" />` to the
integration test project each build with no error.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

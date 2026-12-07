# Web API publish and solution component golden dumps (S.2f6c5b1)

What `tests/Xrmd.Integration.Tests/WebApiComponentProbeTests.cs` saw of four Web API operations (`POST PublishXml`,
`PublishAllXml`, `AddSolutionComponent`, `RemoveSolutionComponent`) and of the same messages through the organization
service's SDK member and through `MetadataOperations.ExecuteAsync(OrganizationRequest, …)`: what each operation answers,
which outcome each input gets, and the `solutioncomponent` rows each case leaves. They were captured on the code before
those routes send their requests through the organization service's model door (plan S.2f6c5b1). Later tasks keep
these files byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is
written once and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion
for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own, imports a solution or publishes over a solution of another test. Requests are sent as the
fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl)`) unless a case names another caller
(`> (as …)` or `=== as … ===`). Each test makes, with fixed ids or a fixed name:

- the probe's own table `new_f6c5bcomp`, user-owned, made once if missing and kept (`WebApiComponentProbeTests.EnsureTableAsync`):
  `new_name` (primary name), `new_text` (text), `new_whole` (whole number) and `new_parentid`, the lookup of the probe's own
  one-to-many relationship `new_f6c5bcomp_parent` from the table to itself. The relationship is there because the table's
  system relationships carry no `MetadataId` in the metadata store, so none of them can be named as a component;
- the global choice `new_f6c5bchoice` (`CreateOptionSet`), the web resource `new_f6c5b.js` (a script, created through the SDK
  member), and a process definition with an activation of it (`workflow` rows of type 1 and 2 on `new_f6c5bcomp`, written
  through the `WorkflowStore` as the solution import writes them, never activated);
- the unmanaged solutions `f6c5bsolution` and `f6c5bother`, and `f6c5bmanaged`, all three created through the SDK member under
  the publisher `testpublisherpb` (`TestPublishers.All`). `f6c5bmanaged` is then marked managed in SQL: the server refuses
  `ismanaged` on a create ("maintained by the solution import"), and the probe runs no import. It is the probe's managed
  solution of the cases below;
- users made in SQL with fixed ids and object ids, each with a role of its own (`WebApiRelationProbeTests.UserAsync`,
  `RoleAsync`), and the non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds). The member with
  the privileges holds `prvWriteSolution` and `prvPublishCustomization` (Global); the member without the privileges holds
  `prvReadSolution` (Global) only. `Faults_are_todays` and `Rows_are_todays` send each `http` case as four callers: the
  administrator, the two members and the non-member. `Answers_are_todays` names the administrator and the two members;
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set (`WebApiFileProbeTests.LockedService`), so the shared organization is
  never locked; for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit;
  for the caller's session of `MetadataOperations`, a connection and transaction of the test's own, committed or rolled
  back by the test.

The publish cases reload the shared metadata cache and change nothing else. The organization row is never written.

Fixed ids are `d0d0d0d0-0000-4000-8000-000f6c5b{n:D4}` (the `f6c5b` range, used by no earlier probe): `Answers_are_todays`
0000 to 0499, `Rows_are_todays` 0500 to 0999, `Faults_are_todays` 1000 to 2999. A test that runs past its range fails.

**Cleanup.** Before each test, the class removes by id what a stopped run may have left in the test's fixed-id range, and in
a `finally` what the test took, each step in a `try`/`finally` of its own: the `solutioncomponent` rows of the probe's
solutions (in SQL, by solution id: the table is not written through the service), the solutions (in SQL, by id), the web
resource (through the SDK member, by id), the process activation and then the definition (through the SDK member, by id),
the global choice (`DeleteOptionSet`, by name, when it exists), the `solutioncomponent` rows left with an `objectid` in the
range (in SQL; deleting a web resource, a process or a global choice removes its rows already, as measured), then the users
and roles with their role assignments and role privileges (`WebApiRelationProbeTests.ForgetPrincipalsAsync`). The table
`new_f6c5bcomp`, its columns and its relationship are kept. The class never calls `PluginTestHelper.ClearAsync` or
`SolutionImportTests.ClearImportAsync`.

### Normalisation

The text is normalised as `WebApiFileProbeTests.Normalize` does it. Ids are written by role (`kit.Name`, `GuardKit.Normalize`):
`{a:table}`, `{a:column new_text}`, `{a:choice}`, `{a:web resource}`, `{a:process definition}`, `{a:f6c5bsolution}`,
`{a:member without the privileges}`… by what they are; every other id numbered `{idN}` in first-seen order (a
`solutioncomponentid` the server gave, a privilege id, the boundary of a batch answer). The base URL is `{base}`. A rows
dump writes no id: each row is written by the role of its solution, of its component and of its root component.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the content type, the body), then the answer (`< status`, the headers the route sets among `OData-Version`, `Content-Type`,
`Location`, `OData-EntityId` and `Preference-Applied`, then the body). An SDK or `MetadataOperations` outcome is one line:
`OK`, the response's type, its `ResponseName` and its results (sorted by key), or the fault as
`exception|code|status|message`. A rows dump (`  rows:`) lists one line per `solutioncomponent` row of the probe's
components outside `Default` (solution, component, `componenttype`, `rootcomponentbehavior`, root component with its type),
ordered by solution then component, then one line `Default:` with the probe's components `Default` holds (component, type,
`rootcomponentbehavior`).

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `answers.txt` | `Answers_are_todays` | What each operation answers. Sections `http` (per caller) and `organization service`. |
| `rows.txt` | `Rows_are_todays` | The rows each case leaves. Section `before the cases`, then one section per caller. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`. |

### What each case reads

`answers.txt`:

- **http**, as the administrator and as each member: `PublishXml` with a `ParameterXml` naming the probe's table, with
  `IEEE754Compatible=true`, with an instance annotation (`@odata.context`) and with `ParameterXml` empty; `PublishAllXml` with
  `{}`, with no body, with `IEEE754Compatible=true` and with an instance annotation; `AddSolutionComponent` of the web
  resource, again, with an instance annotation, with `IEEE754Compatible=true`, with every parameter,
  `IncludedComponentSettingsValues` empty, `DoNotIncludeSubcomponents` null and the parameters in another order, then the
  choice with `AddRequiredComponents`, then the rows; `RemoveSolutionComponent` of the web resource, again, with an instance
  annotation (the choice), with `IEEE754Compatible=true` and with the parameters in another order (each after the web
  resource is added back), then the rows.
- **organization service**, `=== ExecuteAsync(OrganizationRequest) ===`: the typed `PublishXmlRequest` and
  `PublishAllXmlRequest`, plain requests (`PublishXml` with and without `ParameterXml`), the typed
  `AddSolutionComponentRequest` and `RemoveSolutionComponentRequest`, the typed request the process authoring sends (a
  process definition, `AddRequiredComponents` false), a plain `RemoveSolutionComponent`, a plain `AddSolutionComponent` with
  every parameter (`IncludedComponentSettingsValues` an empty `string[]`) and with `IncludedComponentSettingsValues` null,
  `ComponentType` 3 for the relationship (added and removed), the four names in other casings (`publishxml`,
  `PUBLISHALLXML`, `addSolutionComponent`, `removesolutioncomponent`), then the four messages as each member.
  `=== MetadataOperations.ExecuteAsync(OrganizationRequest, …) ===`: the four messages with no session, two names in other
  casings with no session, a caller's session rolled back and one committed (the process authoring's request, the web
  resource into `f6c5bother`, `PublishAllXml`, `PublishXml`, then the rows), the removals in a committed session, then
  three messages with no session as each member.

`rows.txt`, as each of the four callers (`==== as … ====`), each case followed by the rows: the table added, again and
removed; the table with `AddRequiredComponents`, again, again without it, removed; the table with
`DoNotIncludeSubcomponents`, again, again without it, removed; the table with both, one of the columns it brought removed,
the table removed; a column added, again, with `DoNotIncludeSubcomponents`, with `AddRequiredComponents`, removed; the
choice added, again, with `AddRequiredComponents`, removed; the web resource added, again, with `AddRequiredComponents`,
into `f6c5bother`, removed from both; the process definition added, again, with `AddRequiredComponents`, removed; the
activation added, again and removed; the relationship as type 3, as type 10, removed as type 3, added as type 10,
removed as type 10; an unknown id as a web resource (added twice, removed) and as a table; an unsupported type (300,
twice); the web resource as a table; the web resource into
the managed solution; a removal of a component the solution does not hold, of the table from `Default`, of the web resource
from the managed solution, of an unsupported type.

`faults.txt`:

- **http**, as each of the four callers (`=== as … ===`): for each operation the valid request and the inputs that differ
  from it by one: an unknown parameter; each parameter missing, null, of another JSON type, with an annotation
  (`Name@odata.type`), in another casing (its name in lower case, `componentid`, `parameterxml`…) and given twice; for
  `PublishXml` `ParameterXml` empty, not XML and naming an unknown table; for
  `PublishAllXml` `ParameterXml` and an unknown parameter given twice; for `AddSolutionComponent`
  `IncludedComponentSettingsValues` not empty, of numbers and with a null, `ComponentId` not a GUID, in braces and the empty
  GUID, `ComponentType` a fraction, `SolutionUniqueName` empty, unknown and the managed solution, an unknown id, an
  unsupported type, the process activation, a column with `AddRequiredComponents`; for `RemoveSolutionComponent`
  `ComponentId` instead of `SolutionComponent`, `SolutionComponent` without its key, with another property, of another
  `@odata.type`, without `@odata.type`, with its key not a GUID or null, an array, `SolutionUniqueName` empty, unknown, the
  managed solution and `Default`, a component the solution does not hold, an unknown id, an unsupported type; and for every
  operation an empty object, no body, a body that is not JSON and the name in another casing. Each caller's cases end with
  the rows.
- **batch**: each of the four operations alone in a `$batch` change set and as a batch request outside a change set, each
  followed by the rows.
- **organization service**: through the SDK member, the four messages under the migration lock
  (`=== under the migration lock ===`) and in an open change set (`=== in a change set ===`, not committed);
  `=== the parameters ===`: `AddSolutionComponent` and `RemoveSolutionComponent` with each parameter missing, null, in another
  casing (its name in lower case) and of another CLR type, no parameter and an unknown parameter, then
  `IncludedComponentSettingsValues` not empty, `SolutionUniqueName` empty, the managed solution, `Default`, `PublishXml` with
  `ParameterXml` null, an `Int32`, empty and in another casing (`parameterxml`), `PublishAllXml` with an unknown
  parameter, then the four messages as each other caller; `=== MetadataOperations ===`: the
  four messages in a session without a transaction, `WhoAmI`, a request without a name, a null caller and a null request.

## Findings

- **The requests as the route builds them.** Each action reads the body in the body's order, annotations skipped:
  `PublishXml` `ParameterXml` (`String`); `PublishAllXml` no parameter; `AddSolutionComponent` `ComponentId` (`Guid`),
  `ComponentType` (`Int32`), `SolutionUniqueName` (`String`), `AddRequiredComponents` and `DoNotIncludeSubcomponents`
  (`Boolean`), `IncludedComponentSettingsValues` (`String[]`), each only when it is given (`DoNotIncludeSubcomponents` null is
  left unset); `RemoveSolutionComponent` `SolutionComponent` read as `ComponentId` (`Guid`, the key `solutioncomponentid`),
  `ComponentType`, `SolutionUniqueName`.
- **The answers.** The SDK member and `MetadataOperations` answer `PublishXmlResponse` and `PublishAllXmlResponse` named
  `PublishXml` and `PublishAllXml`, and `AddSolutionComponentResponse` and `RemoveSolutionComponentResponse` named
  `AddSolutionComponent` and `RemoveSolutionComponent` with the result `id` (`Guid`), for each casing of the name the cases
  send. The Web API
  answers 204 for the two publish actions and `{ id }` for the two component actions.
- **What a component leaves.** Adding a component twice answers the same `solutioncomponentid` and keeps one row. A table
  added with `AddRequiredComponents` brings every column of the table (its system columns included), each with the table as
  root; adding it again without the flag keeps them, and removing the table removes them. These rows list the table's system
  columns by name, so a platform change that adds a system column to user-owned tables changes `rows.txt` (a hand edit in a
  commit of its own). `DoNotIncludeSubcomponents` sets
  `rootcomponentbehavior` 1 on the table; adding the table again without it sets 0. On a column it changes nothing.
  `ComponentType` 3 is recorded as 10 and removed as either. Removing the one column of a table added with its columns
  removes that row only.
- **`Default`.** The probe's components `Default` holds are the table, the three columns made after it (`new_text`,
  `new_whole`, `new_parentid`), the relationship, the choice, the web resource and the process definition; the columns made
  with the table are not there. No case adds or removes a `Default` row of them.
- **A caller's session.** Through `MetadataOperations` in a caller's session, the rows are written when the test commits and
  absent when it rolls back; the publish messages answer the same response in a session.
- **Cases that cannot be built as described.** A managed solution through an import: the probe runs no import, so its
  managed solution is a solution row of its own marked managed in SQL (see the arrangement). A relationship of the table's
  own system relationships: they carry no `MetadataId`, so the probe adds the relationship `new_f6c5bcomp_parent` to its
  table (made once, kept).
- **Class time**: about 11 s of test time on SQL Server when the class runs alone (`Rows_are_todays` 5 s,
  `Faults_are_todays` 3 s, `Answers_are_todays` 3 s); about 8 s on PostgreSQL. No case uses an own database.

## Divergences

The outcome on today's code:

- **A body parameter given twice.** Every parameter given twice answers 400 "Invalid request body: An item with the same key
  has already been added. Key: … (Parameter 'key')" (`faults.txt`, section `http`).
- **Annotations.** An instance annotation (`@odata.context`) is skipped; a property annotation (`Name@odata.type`) answers
  400 "The parameter '…@odata.type' in the request payload is not a valid parameter for the operation …" (`answers.txt`,
  `faults.txt`).
- **A parameter name in another casing.** Over the Web API, a parameter whose name is in lower case answers 400 "The
  parameter '…' in the request payload is not a valid parameter for the operation …"; through the SDK member, a required
  parameter in lower case answers the "Required parameter '…' … is missing or of the wrong type." fault and an optional one
  answers the response (`faults.txt`).
- **`ParameterXml`.** Over the Web API, `ParameterXml` missing, empty, not XML or naming an unknown table answers 204, and
  null answers 400 "must not be null"; through the SDK member, `ParameterXml` null, an `Int32` or empty answers the response
  (`faults.txt`).
- **A missing required parameter.** `ComponentId`, `ComponentType` or `SolutionUniqueName` missing, or `SolutionUniqueName`
  empty, answers 400 "Required parameter '…' of request '…' is missing or of the wrong type."; for the two component actions an
  empty object and no body answer the same fault for `ComponentId` (`faults.txt`).
- **Nullable and collection parameters.** Over the Web API, `AddRequiredComponents` null and `IncludedComponentSettingsValues`
  null answer 400 "must not be null" while `DoNotIncludeSubcomponents` null is accepted; `IncludedComponentSettingsValues`
  empty is accepted and not empty answers 400 "IncludedComponentSettingsValues is not supported: xrmverse keeps no settings
  with a solution component." (`answers.txt`, `faults.txt`).
- **The SDK member's parameters.** An unknown parameter is ignored; `AddRequiredComponents` a string,
  `DoNotIncludeSubcomponents` an `Int32` and `IncludedComponentSettingsValues` a `List<string>` are accepted, while
  `ComponentId` a string and `ComponentType` an `Int64` answer the required-parameter fault (`faults.txt`, section
  `organization service`).
- **`RemoveSolutionComponent`'s `SolutionComponent`.** Its key `solutioncomponentid` is read as the component's id
  (`ComponentId`), not as the id of a `solutioncomponent` row; it is accepted without `@odata.type`; a `ComponentId` parameter
  answers 400 as not a parameter of the operation (`answers.txt`, `faults.txt`, `rows.txt`).
- **`AddRequiredComponents`.** Accepted as a no-op on the choice and the web resource; on a column and on the process
  definition it answers 400 "AddRequiredComponents is not supported for component type …" (`rows.txt`).
- **Components that are not there.** An unknown id, the empty GUID and the web resource named as a table answer 404 "The
  component … of type … does not exist."; type 300 answers 400 "Component type 300 is not supported by xrmverse."; the
  activation answers 400 "… is an activation, not a process definition …"; a component the solution does not hold answers 404
  (`rows.txt`, `faults.txt`).
- **Solutions.** An unknown solution answers 404; the managed solution answers 400 "The solution 'f6c5bmanaged' is managed:
  its components change only by importing, upgrading or uninstalling it, not through …" for both operations; a removal from
  `Default` answers 400 "A component cannot be removed from the Default solution." (`rows.txt`, `faults.txt`).
- **Names in another casing.** Every route in another casing runs as the canonical name, and the SDK member and
  `MetadataOperations` run each name in another casing the cases send, answering the canonical `ResponseName` (`faults.txt`,
  section `http`; `answers.txt`, section `organization service`).
- **`$batch`.** In a change set, each of the four operations answers 400 "The … message cannot run in a change set: it commits
  in a transaction of its own."; outside a change set each runs (`faults.txt`, section `batch`).
- **The migration lock and an open change set.** Through the SDK member under the migration lock the four messages answer
  503 "The organization is being migrated … Reads are allowed.", and in an open change set 400 "The … message cannot run in a
  change set: it commits in a transaction of its own." (`faults.txt`, section `organization service`).
- **`MetadataOperations`.** A session without a transaction answers `InvalidOperationException` "Metadata writes need a
  transaction: the session has none."; `WhoAmI` and a request without a name answer `NotSupportedException` "Request '…' is
  not a metadata message." (`faults.txt`, section `organization service`).

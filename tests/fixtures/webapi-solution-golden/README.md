# Web API solution golden dumps (S.2f6c5c)

What `tests/Xrmd.Integration.Tests/WebApiSolutionProbeTests.cs` saw of the eight solution operations of the Web API
(`POST ImportSolution`, `ImportSolutionAsync`, `ExportSolution`, `UninstallSolutionAsync`, `StageAndUpgrade`,
`StageAndUpgradeAsync`, `DeleteAndPromote` and `DeleteAndPromoteAsync`) and of the same messages through the organization
service's SDK member: the request each body builds and what the importer, the exporter or the promoter is handed, what each
operation answers, which outcome each input gets, and what each case leaves behind it (the probe's solutions, their
`solutioncomponent` rows and layers, the `importjob` and `asyncoperation` rows). They were captured on the code before those
routes send their requests through the organization service's model door (plan S.2f6c5c). Later tasks keep these files
byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is written once and the
test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

`Reads_are_todays` uses no database: it builds the requests with the metadata store of the shared host and reads them. Every other
test runs on an organization database of its own (`CoreScenarioKit.StartAsync(fx, ownDatabase: true)`), made for the test with the
test publishers (`TestPublishers.EnsureAsync`) and dropped when the test ends; no shared component or solution is touched. Requests
are sent as the fixture's administrator unless a case names another caller (`> (as …)` or `=== as … ===`). Each test makes:

- the probe's solution files, built by the test (`ManagedTestSolution.Build`) under the publisher `testpublisherpb` (prefix `pb`),
  their entries stored without compression and with a fixed date so that the same file has the same bytes on every run:
  the unmanaged `f6c5cunmanaged` 1.0.0.0 (the global choice `new_f6c5cchoice`), the managed `f6c5cmanaged` 1.0.0.0 and 2.0.0.0
  (the global choice `new_f6c5cmchoice`, one option more in 2.0.0.0), and the managed `f6c5cplugin` 1.0.0.0 (a table and a step of
  an SDK plug-in, with its assembly); a body of one byte (`AQ==`) for the cases that do not reach an import;
- in `Answers_are_todays` and `Faults_are_todays`, users made in SQL with fixed ids and object ids, each with a role of its own
  (`WebApiRelationProbeTests.UserAsync`, `RoleAsync`): `f6c5c importer`, `f6c5c exporter` and `f6c5c reader` (the privileges each
  role holds are in the test source), and the non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds);
- for the migration lock, an organization service of the administrator holding a `MigrationLock` instance of its own with a run set
  (`WebApiFileProbeTests.LockedService`); for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed
  without a commit;
- for the section `an organization on the xrmverse SDK`, a second host on an organization database of its own with
  `Sdk:Mode` `none` (`fx.WithOwnDatabase`), dropped when the test ends.

The queued jobs of `Rows_are_todays` and `Answers_are_todays` are run by an `AsyncOperationWorker` of the test's host
(`RunOnceAsync`), only when the organization database held no `asyncoperation` row before the cases (`rows.txt` writes the count:
0): in `Rows_are_todays` after each queued case (`jobs run: N`), in `Answers_are_todays` by the arrangement steps and after each
block of queued messages. In `Faults_are_todays` the queued jobs are counted after each block (`queued jobs:`), then removed, never
run; in its section `an organization on the xrmverse SDK` the jobs are counted before the cases (0), then run (`jobs run: N`).

**State of `f6c5cmanaged` before a case.** In `Answers_are_todays`, before each `StageAndUpgrade`, `StageAndUpgradeAsync`,
`DeleteAndPromote` and `DeleteAndPromoteAsync` case that should find an installed 1.0.0.0 (with the holding 2.0.0.0 for the two
promote messages), the test brings the managed solution to that state as the administrator through the SDK member: it runs the
queued jobs, promotes a holding solution left by an earlier case, uninstalls another version (and runs the job), imports 1.0.0.0,
then the holding 2.0.0.0. One line `arranged: …` names the state and the steps taken (`already` when none was needed); a step that
fails fails the test.

Fixed ids are `d0d0d0d0-0000-4000-8000-000f6c5c{n:D4}` (the `f6c5c` range, used by no earlier probe): `Rows_are_todays` 0000 to
0499, `Answers_are_todays` 0500 to 0999, the values `Reads_are_todays` writes into its bodies 1000 to 1499 (never sent to a
database), `Faults_are_todays` 1500 to 2999, where each import job id and upload id a body carries is an id of its own
(`import job id N`, `upload id N`). A test that runs past its range fails.

**Cleanup.** Each test that writes does so in its own organization database, dropped when the test ends (`await using` of the kit
and of the second host); nothing is written to the shared organization.

### Normalisation

The text is normalised as `WebApiComputeProbeTests.Normalize` does it: the base URL is `{base}`, dates `{date}`, ids by role
(`kit.Name`) as `{a:role}`: the fixed ids by the role the test gives them, `{a:Default}`, `{a:Active}`, `{a:testpublisherpb}`, and
the ids the cases make by what they are when first seen (`{a:solution f6c5cmanaged}`, `{a:choice new_f6c5cchoice}`,
`{a:job 203}`, `{a:import job}`, a second one of a role `… #2`; a rows dump writes the role alone, `job 203`); every other id is numbered `{idN}` in first-seen order. Each of the
probe's files sent in base64 is written by its name (`{file f6c5cmanaged 2.0.0.0}`, also in its JSON-escaped form); an exported
file is written `{exported file}` and followed by its entries (`exported file:`, each entry with its length and, for XML, its text;
another entry as its length and the first 16 hex digits of its SHA-256). In an `importjob` log, the times are `{time}`, the
`start`, `stop` and `datetimeticks` attributes `{ticks}`. A job's `data` is written as its prefixes, then the probe's file by its
name or another file as its digest.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`, the
content type, the body), then the answer (`< status`, the headers the route sets, then the body). An SDK outcome is one line: `OK`,
the response's type, its `ResponseName` and its results (sorted by key), or the fault as `exception|code|status|message`. A rows dump
(`  rows:`) lists the probe's solutions (version, managed, publisher, rank), their `solutioncomponent` rows, the layers of the
probe's choices and solutions, then the `importjob` and `asyncoperation` rows written or changed since the last dump, each block in
ordinal order.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `reads.txt` | `Reads_are_todays` | The request each body builds and what the importer, the exporter or the promoter is handed. One section per operation, then `SDK requests`. |
| `rows.txt` | `Rows_are_todays` | What each case leaves. Sections `before the cases`, `the unmanaged solution`, three `the managed solution` sections, `the other cases`. |
| `answers.txt` | `Answers_are_todays` | What each operation answers. Sections `http` (per caller) and `organization service` (per caller). |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`, `names`, `an organization on the xrmverse SDK`. |

### What each case reads

`reads.txt`, for each operation and each body (`> body`), with `IEEE754Compatible` off and on, one line: what the edge reads of the
request the Web API builds from the body (the request itself is not written). The lines were captured on the code before S.2f6c5c, as
the SDK edge read the SDK request the Web API built then; since S.2f6c5c they are read through the organization service's model door,
from the model request the Web API builds, and stay byte-identical. For the four file messages the file (length
and digest) and each field of the `ImportOptions` that `SolutionImporter.ReadRequest` hands the importer, by name; for `ExportSolution` the name
`SolutionExporter.ReadRequest` reads; for `UninstallSolutionAsync` the `SolutionUniqueName` the edge reads; for the two promote
messages the `UniqueName` the edge's `PromoteName` reads; or the fault (`request:` when the request cannot be built). The bodies:
`CustomizationFile` missing, `null`, `""`, not base64, one byte and a real zip; each Boolean option `true`, `false` and `null`; the
template options `""` and `"x"`; `LayerDesiredOrder` `{}` and `null`; the `ComponentParameters` bodies (`[]`, `[{}]`, a typed item,
`[1]`, `{}`); the `SolutionParameters` bodies (`{}`, the empty guid, a guid, `null`, not a guid, options `[]` and `[{}]`, a property
of another JSON type, an unknown property, an `@odata.type`, every accepted property, an array, a number); `ImportJobId` empty and
set; each `Export*` setting and `Managed` `true`, `false` and `null`; `TargetVersion`; `ExportComponentsParams`; the names missing,
`null`, `""` and set; two refused options together, in both orders. `SDK requests`: a file over the limit and one at the limit, the
parameters of another CLR type, the typed requests, the names in another casing.

`rows.txt`, as the administrator, each case followed by the rows: the import of the unmanaged solution (new, again, again with
`OverwriteUnmanagedCustomizations` and `PublishWorkflows`, then its async form, queued and run) and its export; the managed 1.0,
the holding 2.0, `DeleteAndPromote`, both promote forms with no holding solution, the export of the managed solution, the uninstall
(queued and run); the managed 1.0 again, `StageAndUpgrade` to 2.0, the uninstall, `StageAndUpgrade` of a solution not installed;
the async forms (`ImportSolutionAsync` of the holding 2.0, `DeleteAndPromoteAsync`, `StageAndUpgradeAsync` over 1.0 and of a
solution not installed, each queued and run); the uninstall of the unmanaged and of an unknown solution, the promote forms of an
unknown solution, the export of `Default`, of an unknown solution and of the unmanaged solution after the cases.

`answers.txt`:

- **http**, as the administrator: each operation with the inputs accepted today (an instance annotation,
  `IEEE754Compatible=true`, every accepted option, an empty and an accepted `SolutionParameters`, `false` options, the parameters in
  another order), the queued forms with and without `ImportJobId`, the holding import then both promote forms; then each operation
  once as each other caller, `StageAndUpgrade` and `StageAndUpgradeAsync` from an installed 1.0.0.0 and the promote messages with
  the holding 2.0.0.0 (arranged). The rows after each caller.
- **organization service**: the same messages through `OrganizationService.ExecuteAsync(OrganizationRequest)` as typed and plain
  requests, as the administrator: each of `StageAndUpgrade`, `StageAndUpgradeAsync`, `DeleteAndPromote` and
  `DeleteAndPromoteAsync`, typed and plain, from the arranged state, and the 2.0-over-2.0 and no-holding cases; then the typed
  requests as each other caller, from the arranged state. The rows after each caller.

`faults.txt`:

- **http**, as each of the five callers (`=== as … ===`): for each operation the valid request (a file of one byte, an unknown
  solution) and the requests that differ from it by one input: an unknown parameter; each parameter missing, `null`, of another
  JSON type, with an annotation (`Name@odata.type`), in another casing and given twice; then the bodies of `reads.txt` but the real
  zip, `IEEE754Compatible=true`, an empty object, no body, a body that is not JSON and the name of the operation in lower case.
- **batch**: each operation alone in a `$batch` change set and as a batch request outside a change set.
- **organization service**: through the SDK member, the eight messages under the migration lock, in an open change set (not
  committed), as the administrator and as each other caller; `=== the parameters ===`: a file over the limit, the parameters of
  another CLR type, an unknown parameter, the names empty.
- **names**: the eight messages with no parameter through the SDK member; `importSolution`, `EXPORTSOLUTION`, `deleteandpromote`,
  `ExecuteAsync`, `CloneAsPatch` and `CloneAsSolution` through the SDK member, the first four through the model door, and
  `CloneAsPatch`, `CloneAsSolution` and `ExecuteAsync` over the Web API.
- **an organization on the xrmverse SDK**: `ImportSolution`, `StageAndUpgrade`, `ImportSolutionAsync` and `StageAndUpgradeAsync` of
  `f6c5cplugin`, then the rows (the probe's solutions, their `solutioncomponent` rows by type, the `importjob` and `asyncoperation`
  rows), the queued jobs run, and the rows again.

Every case named here is in a golden file; no case was left out.

## Findings

- **The requests as the route builds them.** Each action reads the body in the body's order, instance annotations skipped, with
  these CLR types: `Boolean`, `Byte[]` (`CustomizationFile`), `Guid` (`ImportJobId`), `String`, `LayerDesiredOrder`,
  `EntityCollection` (`ComponentParameters`: no entity name; each item an `Entity` with the logical name of its `@odata.type`, or
  none, and an empty id), `SolutionParameters` and `ExportComponentsParams`. On `ImportSolution` and `ImportSolutionAsync`, the
  Web API-only `StageAndUpgrade` and `SchemaUpdatesOnly` are dropped when `false`.
- **The answers.** The SDK member answers `ImportSolutionResponse`, `ImportSolutionAsyncResponse` (`AsyncOperationId`,
  `ImportJobKey` as a string), `ExportSolutionResponse` (`ExportSolutionFile`), `StageAndUpgradeResponse`,
  `StageAndUpgradeAsyncResponse`, `UninstallSolutionAsyncResponse` (`AsyncOperationId`), `DeleteAndPromoteResponse` and
  `DeleteAndPromoteAsyncResponse`, each named after its message. Over the Web API, `ImportSolution` answers 204; the other
  operations 200 with their results.
- **Jobs.** The queued forms write `asyncoperation` rows of operation type 203 (name and message `ImportSolution`, for
  `ImportSolutionAsync`), 207 (`DeleteAndPromote`), 208 (`UninstallSolution`) and 211 (`StageAndUpgrade`); a job's `data` carries
  prefixes (`overwrite:`, `publishworkflows:`, …) then the file in base64.
- **Cases that cannot be built as described.** None.
- **Class time**: about 60 to 65 s of test time on SQL Server when the class runs alone (`Faults_are_todays` 31 to 36 s,
  `Answers_are_todays` 16 to 18 s, `Rows_are_todays` 12 s, `Reads_are_todays` 0.3 s; an own organization database starts in about
  7 to 11 s); about 38 s on PostgreSQL (own database about 4 s).

## Divergences

The outcome on today's code:

- **A body parameter given twice.** Answers 400 "Invalid request body: An item with the same key has already been added. Key: …"
  (`faults.txt`, section `http`).
- **A parameter name in another casing** or with a property annotation (`Name@odata.type`) answers 400 "The parameter '…' in the
  request payload is not a valid parameter for the operation …" (`faults.txt`).
- **Options xrmverse does not take.** `ConvertToManaged`, `IsTemplateMode`, `StageAndUpgrade` on `ImportSolution`,
  `LayerDesiredOrder`, a non-empty `ComponentParameters` and a `SolutionParameters` with a value answer 400 "… is not supported: …"
  (`faults.txt`, `reads.txt`).
- **`ExportSolution` with `Managed` null** answers 400 "The parameter 'Managed' of operation 'ExportSolution' must not be null."
  (`answers.txt`, `faults.txt`); an `Export*` setting null is accepted.
- **Exports.** The export of a managed solution or of `Default` answers 400; of an unknown solution, 404 (`rows.txt`).
- **`StageAndUpgrade` of a solution not installed** installs it and answers 200 (`answers.txt`, `rows.txt`).
- **`UninstallSolutionAsync` of an unmanaged solution** answers 400 (`rows.txt`).
- **`$batch`.** In a change set, every operation but `ExportSolution` answers 400 "The … message cannot run in a change set: it
  commits in a transaction of its own."; outside a change set each runs as alone (`faults.txt`, section `batch`). Under the
  migration lock the SDK member answers 503 for every message but `ExportSolution` (`faults.txt`).
- **Other names.** Through the SDK member, a name in another casing answers `NotSupportedException` "Request '…' is not supported
  yet."; through the model door, "The model door of the organization service does not take '…' yet: use the SDK member."
  `CloneAsPatch` and `CloneAsSolution` answer 400 "… is not supported: solution patches are not supported yet by xrmverse.";
  `ExecuteAsync` over the Web API answers 404 "Resource not found for the segment 'ExecuteAsync'." (`faults.txt`, section `names`).
- **An organization on the xrmverse SDK.** For a solution with an SDK plug-in assembly: `ImportSolution` and `StageAndUpgrade`
  answer 400 `0x80090900`; `ImportSolutionAsync` and `StageAndUpgradeAsync` answer 200 with a queued job, which ends failed
  (`statecode` 3, `statuscode` 31) with the same message, its import job logged as a failure; the solution is not installed
  (`faults.txt`).

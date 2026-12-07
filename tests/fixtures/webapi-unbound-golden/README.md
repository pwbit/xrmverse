# Web API file, seed and read action golden dumps (S.2f6c5a)

What `tests/Xrmd.Integration.Tests/WebApiUnboundProbeTests.cs` saw of fourteen Web API operations
(`POST InitializeFileBlocksUpload`, `UploadBlock`, `CommitFileBlocksUpload`, `InitializeFileBlocksDownload`, `DownloadBlock`,
`DeleteFile`, `GetTrackingTokenEmail`, `CloneAsPatch`, `CloneAsSolution`, `SetAutoNumberSeed`; `GET RetrieveExchangeRate(…)`,
`RetrieveFormattedImportJobResults(…)`, `GetAutoNumberSeed(…)`, `GetNextAutoNumberValue(…)`) and of the same messages through
the organization service's SDK member: what a step, a webhook and a queued job see behind each operation, what each operation
answers, and which outcome each input gets. They were captured on the code before those routes send their requests through
the organization service's model door (plan S.2f6c5a, Task 1). Later tasks keep these files byte-identical. The same
write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and
an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). Each test uses:

- the probe's own table `new_f6c5aseed`, user-owned, made once if missing and kept (`WebApiUnboundProbeTests.EnsureTableAsync`):
  `new_name` (primary name), `new_doc` (file, 1 KB), `new_pic` (image, the primary image, full image kept), `new_code` (text
  with the `AutoNumberFormat` `F6C5A-{SEQNUM:5}`), `new_text` (text without a format), `new_memo` (multiline text) and
  `new_whole` (whole number). Its rows are made through the SDK member with fixed ids; a file is uploaded through the SDK
  member (600 fixed bytes, `text/plain`), an image is set by an Update with a fixed PNG;
- a currency of its own (ISO code `QFX`, rate 1.25, precision 2) with a fixed id, and the organization's base currency
  (read, never written);
- `importjob` rows with a fixed id (a log of two components, one failed; an empty log; no log), written through the core
  as the solution import writes them (as `Caller.Internal`);
- users made in SQL with fixed ids and object ids, each with a role of its own (`WebApiRelationProbeTests.UserAsync`,
  `RoleAsync`), and the non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser` holds). The member with
  the privileges holds every right on `new_f6c5aseed` (Global), read on `importjob` and `transactioncurrency` (Global) and
  `prvWriteAttribute`; the member without the privileges holds Basic read on `account` only. `Faults_are_todays` sends each
  `http` case as four callers: the administrator, the two members and the non-member. `Answers_are_todays` names the
  administrator and the two members. `Contexts_are_todays` names the three other callers; its two members also hold Global
  create on `pb_pipe2log`;
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to, and the
  test plug-in `ContextDumpPlugin` (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`);
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`:
  `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- the stored sequence of `new_code` (`AutoNumberSequences.ReadSql`), written after each autonumber case as
  `sequence: seed N, next M`; each section that reads it first restarts it at 1000 through the SDK member
  (`SetAutoNumberSeed`), the only seed the probe sets, and only on its own table;
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set (`WebApiFileProbeTests.LockedService`), so the shared organization is
  never locked; for the change set, `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit.

The organization row itself is never written.

Fixed ids are `d0d0d0d0-0000-4000-8000-000f6c5a{n:D4}` (the `f6c5a` range, used by no earlier probe): contexts 0000 to
0499, answers 0500 to 1499, faults 1500 to 2999.

**Cleanup.** Before each test, the class removes by id what a stopped run may have left in the test's fixed-id range: the
rows of `new_f6c5aseed` with their files (`fileattachment` rows, the stored blobs and the upload sessions), the
`importjob` rows, the currencies, and the users and roles with their role assignments and role privileges
(`WebApiRelationProbeTests.ForgetPrincipalsAsync`); `Contexts_are_todays` also removes its webhook endpoint. In a
`finally`, each step in a `try`/`finally` of its own, by id: the steps the test registered (by the ids their registration
returned) and the plug-in types it registered, then the step registry is invalidated; the webhook endpoint, its steps and
its secret; the same kinds of rows as before the test, for the ids the test took; the staged upload blobs that were not
there before the test; the `pb_pipe2log` rows and the `asyncoperation` rows that were not there before the test (the ids
read before, deleted one by one). The class itself never calls `PluginTestHelper.ClearAsync` or
`SolutionImportTests.ClearImportAsync`.

### Normalisation

The text is normalised as `WebApiFileProbeTests.Normalize` does it. Ids are written by role (`kit.Name`,
`GuardKit.Normalize`): `{a:member}`, `{a:row with a file}`, `{a:file of row with a file}`, `{a:currency}`, `{a:base
currency}`, `{a:import job with a log}`… by what they are; `{user}`, `{businessunit}`, `{organization}`, `{empty}` for the
kit's own; every other id numbered `{idN}` in first-seen order (a file id the server gave, a correlation id, the boundary of
a batch answer). The base URL is `{base}`; a file continuation token `{token}`; an ISO date of 2024 or later `{date}`; an
etag `W/"{etag}"`; `versionnumber` `"{version}"` in JSON and `{version}` in a dump or a queued context; a base64 value of 44
characters or more by its length and hash. Base64 text with a `+` is written by the JSON writer as `+` and is then
kept as it is: those values come from the fixed bytes of the probe, so they are the same on every run. The queued jobs of
a case are sorted by their normalised text (`WebApiBulkProbeTests.OrderedJobsAsync`).

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, the headers the route sets among `OData-Version`,
`Content-Type`, `Location`, `OData-EntityId` and `Preference-Applied`, then the body). In `contexts.txt` each case is then
followed by `dumps: N` and each dump in sequence order, `webhook bodies: N` and each `RemoteExecutionContext` JSON, and
`queued jobs: N` with each job's message, operation type, state and stored context. The steps of one stage have distinct
ranks (dumps 1, webhook 3, asynchronous dump 5), so their order is fixed. An SDK outcome is one line: `OK`, the response's
type, its `ResponseName` (`(null)` when it has none) and its results (sorted by key), or the fault as
`exception|code|status|message`.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | What a step sees behind each operation. Sections `registrations`, `file blocks`, `DeleteFile`, `GetTrackingTokenEmail`, `RetrieveExchangeRate`, `RetrieveFormattedImportJobResults`. |
| `answers.txt` | `Answers_are_todays` | What each operation answers. Sections `file blocks`, `DeleteFile`, `GetTrackingTokenEmail`, `RetrieveExchangeRate`, `RetrieveFormattedImportJobResults`, `autonumber`, `organization service`. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`. |

### What each case reads

`contexts.txt`: the test attempts to register `ContextDumpPlugin` at stages 10, 20 and 40, a synchronous webhook step at
40 and an asynchronous `ContextDumpPlugin` step at 40 on each of the five file block messages, DeleteFile,
GetTrackingTokenEmail and RetrieveExchangeRate (no table), and on Retrieve of `importjob`.

- **registrations**: one line per attempted registration: its outcome.
- **file blocks**: a whole upload (`InitializeFileBlocksUpload`, `UploadBlock`, `CommitFileBlocksUpload`) and a whole
  download (`InitializeFileBlocksDownload`, `DownloadBlock`) of a row as the administrator, then the row's stored file
  columns, its `fileattachment` rows and its upload sessions.
- **DeleteFile**: a file of a file column, a file of an image column, a file deleted already, a file that never existed
  (then the two rows' stored state), then the same four inputs as each other caller (a file and an image of a row of its
  own).
- **GetTrackingTokenEmail**: `Subject` absent, null, a string and a number, then a string as each other caller.
- **RetrieveExchangeRate**: the base currency, the probe's currency and an unknown id, then the probe's currency as each
  other caller.
- **RetrieveFormattedImportJobResults**: a job with a log, as the administrator and as each other caller (the job read is
  the Retrieve of `importjob` the steps are registered on).

`answers.txt`:

- **file blocks**: a whole upload and download as the administrator and as each member; a download of the first 100
  bytes and from byte 500 past the end; `Offset` and `BlockLength` as strings with `IEEE754Compatible=true`, and as numbers
  with it; an annotation in the body; the column in another casing; an upload and a download of an image column.
- **DeleteFile**: a file of a file column and of an image column, a file deleted already, a file that never existed, a
  file as each member.
- **GetTrackingTokenEmail**: `Subject` absent, null, a string and a number, as the administrator and as each member.
- **RetrieveExchangeRate**: the base currency, the probe's currency and an unknown id as the administrator and as each
  member; the id as an alias, in upper case, and with spaces around the parameter.
- **RetrieveFormattedImportJobResults**: a job with a log, a job with an empty log and a job without a log, as the
  administrator and as each member; the id as an alias.
- **autonumber**: with the stored sequence after each call: the seed and the next value at the default seed (1000); the
  functions with aliases, quoted and unquoted, and the parameters in another order; `SetAutoNumberSeed` with `Value` an
  `Int32`, an `Int64` beyond `Int32`, a string with `IEEE754Compatible=true` and zero, with the reads after each; the next
  value after a Create took a number (the number the row took is written too); the table and the column in upper case;
  an annotation in the body; the action and the functions in lower and upper case; the three operations as each member.
- **organization service**: the autonumber messages through the SDK member: the typed requests, `Value` an `Int32`, an
  `Int64` beyond `Int32` and zero, plain `OrganizationRequest`s, the table and the column in upper case, the names in
  other casings, the next value after a Create took a number, and the messages as each member.

`faults.txt`:

- **http**: for each operation the valid request (where it exists) and the inputs that differ from it by one: an unknown
  parameter; each parameter missing, null, of another JSON type, with an annotation and given twice; no body (for each
  action); for `Target` (of both initialize actions) a string,
  an unknown table, another property, no key, no `@odata.type` and a row that does not exist; a column that is not a file
  column and an unknown column; for the tokens an unknown token and the upload token on a download; for `DownloadBlock`
  `Offset` a string with and without `IEEE754Compatible=true`, not a number, a fraction, negative and past the end, and
  `BlockLength` zero and beyond `Int32`; for `DeleteFile` a file deleted already, a file that never existed, a record id,
  `FileId` not a GUID, in braces and the empty GUID, an instance annotation; for `GetTrackingTokenEmail` `Subject` an
  object and a boolean, a body that is not JSON; for the two GUID functions a row that does not exist, the parameter
  missing, no parameter list, not a GUID, the empty GUID, quoted, an alias the query lacks, given twice, an unknown
  parameter and the parameter in another casing, for RetrieveExchangeRate also in braces, an alias with a quoted value, an
  empty alias and `POST`, for RetrieveFormattedImportJobResults also an alias that is not a GUID and the id of another
  table; for `CloneAsPatch` and
  `CloneAsSolution` an empty body, no body, an empty object, a body with parameters and a body that is not JSON; for the
  autonumber operations `Value` a string, not a number, a fraction and negative, an unknown table, an unknown column, the
  columns `new_text`, `new_memo`, `new_whole`, `new_doc` and `new_pic` (and for `SetAutoNumberSeed` `new_name` and the
  primary key), `EntityName` empty;
  for the two autonumber functions no parameter, no parameter list, each parameter given twice, the parameter in another
  casing, a value unquoted, double-quoted, without a value, an alias the query lacks, an empty alias, an alias of an empty
  quoted value, an empty quoted value, a quote in a value, `POST`; and every operation's name in another casing. Each
  case as the four callers (`=== as … ===`).
- **batch**: each of the fourteen operations alone in a `$batch` change set and as a batch request outside a change set,
  then the stored sequence.
- **organization service**: through the SDK member, the fourteen messages under the migration lock
  (`=== under the migration lock ===`) and in an open change set (`=== in a change set ===`, not committed), then the
  stored sequence; eight names in other casings (`=== the names in other casings ===`); then each autonumber message
  (`=== the autonumber messages ===`) valid, each parameter missing, no parameter, each parameter null, `EntityName` empty
  and an `EntityReference`, `AttributeName` a number, `Value` an `Int32`, a string, a decimal, a short, negative and the
  largest `Int64` (for `SetAutoNumberSeed`), an unknown parameter, an unknown table, an unknown column, each column of
  another kind, the table and the column in upper case, the cases of each message followed by the stored sequence; then
  the queued jobs.

## Findings

- **The requests as the routes build them.** The actions read the body in the body's order: `InitializeFileBlocksUpload`
  `Target` (`EntityReference`), `FileName` and `FileAttributeName` (`String`); `UploadBlock` `BlockId` (`String`),
  `BlockData` (`Byte[]`), `FileContinuationToken` (`String`); `CommitFileBlocksUpload` `FileName`, `MimeType` (`String`),
  `BlockList` (`String[]`), `FileContinuationToken`; `InitializeFileBlocksDownload` `Target`, `FileAttributeName`;
  `DownloadBlock` `Offset`, `BlockLength` (`Int64`, a string with `IEEE754Compatible=true` read as `Int64`),
  `FileContinuationToken`; `DeleteFile` `FileId` (`Guid`); `SetAutoNumberSeed` `EntityName`, `AttributeName` (`String`),
  `Value` (`Int64`, whatever JSON form); `GetTrackingTokenEmail` `Subject` (`String`) only when it is given and not null.
  The two autonumber functions hold `EntityName` and `AttributeName` (`String`) in the URL's order; the two GUID functions
  hold their one `Guid`; `CloneAsPatch` and `CloneAsSolution` send a request without a parameter.
- **The job read through the model door.** The `importjob` row read as a model `Retrieve` and through `RetrieveAsync`, and
  DeleteFile, GetTrackingTokenEmail and RetrieveExchangeRate as a model request and through the SDK member, gave the same
  answers, faults and contexts (the dumps at 10, 20 and 40, the webhook body and the queued context) for each caller: the
  same checks and the same run as the SDK edge. `CoreOperations.TableOf` and `EntityOf` accept and refuse `importjob` and
  other names alike.
- **The model answers.** `SdkMessages.ToModel` keeps the response name and the CLR type and value of every result of every
  typed response the SDK member answered for these messages (`String`, `Guid`, `Int64`, `Boolean`, `Decimal` with its
  scale, `Byte[]`), and of a `TrackingToken` answer, an `Int32`, a null and an absent result built by hand. On the model path the results are `FileContinuationToken`, `FileName` (`String`), `FileId` (`Guid`),
  `FileSizeInBytes` (`Int64`), `IsChunkingSupported` (`Boolean`), `Data` (`Byte[]`), `ExchangeRate` (`Decimal`),
  `FormattedResults` (`String`), `AutoNumberSeedValue` and `NextAutoNumberValue` (`Int64`).
- **The autonumber messages.** `new SdkMirror().In(request)` keeps `EntityName`, `AttributeName` and `Value` (`Int32` or
  `Int64`) as given. The typed responses `SetAutoNumberSeedResponse`, `GetAutoNumberSeedResponse` and
  `GetNextAutoNumberValueResponse` have no `ResponseName` (`(null)`). Only a text column with an `AutoNumberFormat` is an
  autonumber column; every other column of the table (lookup, date, file, image, unique identifier, memo, whole number,
  big integer, state, status and text without a format) is refused.
- **`FormattedResults`.** The workbook is built from the stored log and is the same text on every run, so the golden holds
  it whole.
- **Cases that cannot be built as described.** The answer of `GetTrackingTokenEmail` with a token: tracking tokens are off
  in the shared organization (it has no `trackingprefix`) and the probe never writes the organization row, so every case of
  it pins the fault. The seed "before any seed": the sequence exists from the column's creation, so the probe restarts it
  at the default seed 1000 through the SDK member and reads it there. The `importjob` rows: an import job is the record a
  solution import writes for its own run, and running an import would touch the shared organization's solutions, so the
  probe writes its jobs through the core as the solution import writes them (as `Caller.Internal`), each with a fixed log.
- **Class time**: about 12 s of test time on SQL Server when the class runs alone (`Contexts_are_todays` 7 s,
  `Faults_are_todays` 4 s, `Answers_are_todays` 1 s); about 8 s on PostgreSQL. No case uses an own database.

## Divergences

The outcome on today's code:

- **A body parameter given twice.** Every action parameter given twice answers 400 "Invalid request body: An item with the
  same key has already been added. Key: … (Parameter 'key')" (`faults.txt`, section `http`).
- **A function parameter given twice.** `EntityName` or `AttributeName` given twice answers 400 "… is given more than
  once.", while `TransactionCurrencyId` and `ImportJobId` given twice, or followed by an unknown parameter, answer 400
  "Invalid … '…' for function …: a GUID is expected." with the rest of the list as the value (`faults.txt`, section `http`).
- **The empty GUID.** `ImportJobId` the empty GUID answers 400 "Required parameter 'ImportJobId' … is missing.", while
  `TransactionCurrencyId` and `FileId` the empty GUID answer 404 (`faults.txt`, section `http`).
- **A missing parameter.** The two GUID functions without their parameter, and every function with an empty parameter list,
  answer 404 "Resource not found for the segment …", while one autonumber function parameter missing answers 400; a
  missing `FileAttributeName` answers "Attribute '' not found …" and a missing `FileContinuationToken` "The file
  continuation token is not valid …" rather than a required-parameter fault (`faults.txt`, section `http`).
- **Names in another casing.** Every route in another casing runs as the canonical name (`faults.txt`, section `http`;
  `answers.txt`, section `autonumber`). Through the SDK member, DeleteFile, RetrieveExchangeRate, GetTrackingTokenEmail,
  InitializeFileBlocksUpload and the autonumber messages in another casing run, while RetrieveFormattedImportJobResults,
  CloneAsPatch and CloneAsSolution in another casing fail with `NotSupportedException` ("Request '…' is not supported
  yet.") rather than a fault (`faults.txt`, section `organization service`; `answers.txt`, section `organization service`).
- **Column names in another casing.** The autonumber operations accept the table and the column in upper case, while
  `InitializeFileBlocksDownload` with the column in upper case answers 400 "Attribute 'NEW_DOC' not found …"
  (`answers.txt`).
- **`Value` of SetAutoNumberSeed.** Over the Web API, a number (`Int32` or beyond) and zero are accepted, a string only with
  `IEEE754Compatible=true`, a fraction and a negative value answer 400. Through the SDK member, an `Int32` and an `Int64`
  (the largest included) are accepted and a string, a decimal or a short answer 400 "Required parameter 'Value' … is
  missing or of the wrong type." (`answers.txt`, `faults.txt`).
- **An unknown parameter.** Over the Web API every operation refuses it with 400; through the SDK member the autonumber
  messages ignore it (`faults.txt`).
- **Function values.** An alias value of an autonumber function is accepted quoted or unquoted, while an inline value must
  be quoted; an empty quoted value, inline or as an alias, reaches the message and answers 400 "Required parameter … is
  missing or of the wrong type." (`answers.txt`, `faults.txt`, section `http`).
- **`GetTrackingTokenEmail`'s `Subject`.** `Subject` null is the same request as `Subject` absent; a number, an object or a
  boolean answers 400 "… must be an Edm.String." (`answers.txt`, `faults.txt`).
- **The patch actions.** `CloneAsPatch` and `CloneAsSolution` answer 400 "… is not supported: solution patches are not
  supported yet by xrmverse." for every body except one that is not JSON, which answers the body's 400 first
  (`faults.txt`, section `http`).
- **`$batch`.** In a change set, the four functions answer 400 "A GET request is not allowed in a change set.",
  `SetAutoNumberSeed` answers 400 "The SetAutoNumberSeed message cannot run in a change set: it commits in a transaction of
  its own.", and `CloneAsPatch` and `CloneAsSolution` answer 400 "The request '…' cannot run in a change set: only record
  writes, $ref and actions can."; the other operations run. Outside a change set every operation runs (`faults.txt`,
  section `batch`).
- **The migration lock.** Through the SDK member under the migration lock, RetrieveFormattedImportJobResults and
  RetrieveExchangeRate run, while every other message, the file downloads, GetAutoNumberSeed and GetNextAutoNumberValue
  included, answers 503 "The organization is being migrated … Reads are allowed." (`faults.txt`, section
  `organization service`).
- **An open change set.** Through the SDK member in an open change set, the file block messages, DeleteFile,
  RetrieveFormattedImportJobResults and RetrieveExchangeRate run, while the three autonumber messages, the two reads
  included, answer 400 "The … message cannot run in a change set: it commits in a transaction of its own." (`faults.txt`,
  section `organization service`).

# Web API file golden dumps (S.2f6c2)

What `tests/Xrmd.Integration.Tests/WebApiFileProbeTests.cs` saw of the Web API's file and image column routes
(`PATCH {entityset}({id})/{column}` as a single request and as a chunked upload, `GET` of the property and of `$value`,
`DELETE`) and of `/Image/download.aspx`: what a step, a webhook and a queued job see of the five file block messages the
routes run (`InitializeFileBlocksUpload`, `UploadBlock`, `CommitFileBlocksUpload`, `InitializeFileBlocksDownload`,
`DownloadBlock`) and of the `Retrieve` the image downloads run, what a step that changes an input or an output does to the
stored rows and the answer, which outcome each input gets, and what each route answers. They were captured on the code
before those routes send their requests through the organization service's model door (plan S.2f6c2, Task 1). Later tasks
keep these files byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file
is written once and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending
conversion for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). Each test uses:

- the tables `new_f4files` (`new_doc`, a file column of 1 KB at most; `new_pic`, an image column that stores the full
  image; `new_text`) and the elastic table `new_f4elastic` (`new_doc`) of `FileMessageProbeTests`
  (`FileMessageProbeTests.EnsureTablesAsync`: made if missing, kept); rows of `new_f4elastic` are stored with the partition
  `f6c2-partition`;
- fixed bytes: a 600-byte file (`i * 7 + 3`), a file of one block and one byte (`FileColumnService.MaxBlockSize` + 1 bytes,
  `i * 7 + 5`), the 300 x 200 PNG of `RowKit.ImageBytes` (766 bytes) and a 60 x 40 JPEG of 537 bytes held in the test as
  base64 (so that its hash does not depend on an encoder);
- users made in SQL with fixed ids and object ids, each with a role of its own: a member with the privileges (Global
  create, read, write, delete, append and append to on `new_f4files` and `new_f4elastic`) and a member without the
  privileges (Basic `prvReadAccount`); and the non-member of `WebApiRecordProbeTests` (an Entra object id no `systemuser`
  holds);
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to;
- the test plug-ins `ContextDumpPlugin`, `BridgeProbePlugin` and `OutputEditorPlugin`
  (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`). `BridgeProbePlugin` gained two value kinds for this item,
  additive only: `long:{value}` and `bytes:{base64}`;
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set, so the shared organization is never locked; for the change set,
  `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit;
- for an image without a full image and for a secured image column, `new_pic`'s metadata changed in the metadata store
  for the case (`InMemoryMetadata.ChangeColumn`: `CanStoreFullImage` false, or `IsSecured` true) and restored in a
  `finally`.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000f6c2{n:D4}` (the `f6c2` range, used by no earlier probe): contexts 01xx, steps
02xx, faults 03xx to 05xx, answers 06xx; 1xxx and 20xx are kept for the tests of Tasks 2 and 3.

**Cleanup.** What the class removes itself, before each test and in a `finally`, each step in a `try`/`finally` of its
own, by id: the steps the test registered (by the ids their registration returned) and the plug-in types it registered,
then the step registry is invalidated; the webhook endpoint, its steps and its secret; the rows of the test with their
upload and download sessions, `fileattachment` rows and blobs (`FileMessageProbeTests.ForgetAsync`, after the pending
file deletions are drained); the staging folders of chunked uploads that were not there before the test; the users and
roles with their role assignments and role privileges; the `pb_pipe2log` rows and the `asyncoperation` rows that were not
there before the test (the ids read before, deleted one by one). The class never calls `PluginTestHelper.ClearAsync` or
`SolutionImportTests.ClearImportAsync`.

### Normalisation

Ids are written by role (`kit.Name`, `GuardKit.Normalize`): `{a:file row, member}`, `{a:image id of the row of a PNG}`,
`{a:member}`… by what they are; `{user}`, `{businessunit}`, `{organization}`, `{empty}` for the kit's own; every other id
numbered `{idN}` in first-seen order. The base URL is `{base}`; an ISO date of 2024 or later `{date}`; an etag
`W/"{etag}"`; `versionnumber` `"{version}"` in JSON and `{version}` in a dump or a queued context; a row version
`{rowversion}`; the session token of an elastic write (`x-ms-session-token`) `"0:{version}"` in a dump, a webhook body and
a queued context; a custom table's object type code in a fault text `OTC={otc}`. Beyond that:

- **Tokens.** A file continuation token and a chunked upload's `sessiontoken` (64 characters of base64url) is `{token}`,
  wherever it shows: a header, a `Location`, a body, a dump.
- **Bytes.** A request or answer body that is not JSON, text or multipart is written as `body: length N sha256 H`; in a
  multipart answer, the body of each inner answer that is not JSON or text likewise. A byte value in a dump
  (`Byte[]:…`), a base64 value of 44 characters or more in a body, a webhook body or a queued context (`base64 of length N
  sha256 H`), and a JSON array of more than 32 numbers in a webhook body (a byte array) are written by length and hash.
- **Order.** The queued jobs of a case are sorted by their normalised text; the sessions of a row (opened in the same
  instant, read back in no stable order) are sorted by their normalised line.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, the headers the route sets: `OData-Version`,
`Content-Type`, `Location`, `x-ms-chunk-size`, `x-ms-file-name`, `x-ms-file-size`, `mimetype`, `Content-Range`,
`Content-Length`, `Accept-Ranges` and the others the route answers with, then the body). Then what the case reads behind
it: `dumps: N` and each dump in sequence order, `webhook bodies: N` and each `RemoteExecutionContext` JSON, `queued jobs:
N` with each job's message, operation type, state and stored context, and `stored:` the rows read back in SQL (the file
and image columns, their sessions with their caller, column, file name and block count, `fileattachment` rows, and the
blobs by length and hash). In `contexts.txt` the steps of one stage have distinct ranks (dumps 1, webhook 3, asynchronous
dump 5), so their order is fixed.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | What a step sees. Sections `registrations`, `single-request upload`, `chunked upload`, `download`, `property and delete`, `single-request upload of more than one block`. |
| `steps.txt` | `Steps_are_todays` | What a step that changes an input or an output does. Sections `inputs at 20`, `outputs at 40`. |
| `faults.txt` | `Faults_are_todays` | The outcome of each input. Sections `http` (per caller), `batch`, `organization service`. |
| `answers.txt` | `Answers_are_todays` | What each route answers. Sections `upload`, `$value`, `property`, `a secured image column`, `/Image/download.aspx`, `delete`. |

### What each case reads

`contexts.txt`: `ContextDumpPlugin` at stages 10, 20 and 40 (rank 1), a synchronous webhook step at 40 (rank 3) and an
asynchronous `ContextDumpPlugin` step at 40 (rank 5) on each of the five file block messages; a
`ContextDumpPlugin` step and a webhook step on `Retrieve` and `Update` of `new_f4files` and of `new_f4elastic`.

- **registrations**: one line per step: `registered` or the registration's fault, including those of a dump step
  (rank 2) and a webhook step (rank 4) on each file block message with the table `new_f4files`; each line holds the
  registration's outcome.
- **single-request upload**: a file of 0 bytes, a file of one block (600 bytes), an image.
- **chunked upload**: the start, then two chunks of 300 bytes.
- **download**: `$value` of a file, with `Range: bytes=100-199` and `bytes=500-`; `$value` of an image with
  `size=full` and its thumbnail; `/Image/download.aspx` of the thumbnail and with `Full=true`.
- **property and delete**: the property of a file, of an image and of a file of a `new_f4elastic` row stored with a
  partition; `DELETE` of a file, of a file of that `new_f4elastic` row and of an image.
- **single-request upload of more than one block**: a file of two blocks (`MaxBlockSize` + 1 bytes) on `new_f4elastic`.
  The three synchronous dump steps on `UploadBlock` are unregistered first: a dump of a 4 MB block is longer than
  `pb_pipe2log.pb_data` holds (100,000 characters), and its insert is refused, which fails the upload. The webhook step and
  the asynchronous step on `UploadBlock` stay.

`steps.txt`: per case the step's registration line (`registered` or the fault), the request and the answer, the
queued jobs and the stored rows.

- **inputs at 20**: a `BridgeProbePlugin` step at 20 that sets `FileName` of InitializeFileBlocksUpload (a single-request
  and a chunked upload), `BlockData` of UploadBlock, `MimeType` of CommitFileBlocksUpload (a single-request and a chunked
  upload), and `BlockLength` of DownloadBlock (`$value`, with a `Range` and with `size=full`).
- **outputs at 40**: a step at 40 that sets `FileContinuationToken` of InitializeFileBlocksUpload (a chunked and a
  single-request upload); `FileName` of InitializeFileBlocksDownload to a text and to null, `FileSizeInBytes` to less and
  to more than the file holds (with a `Range`), `FileName` of an image's download (`size=full`); `Data` of DownloadBlock
  (`$value`, with a `Range`, `/Image/download.aspx` with `Full=true`); and an `OutputEditorPlugin` step at 40 on `Retrieve`
  of `new_f4files` that replaces `new_doc`, replaces `new_pic`, or replaces each text value (the property, `$value` and
  `/Image/download.aspx` of the thumbnail, `size=full`).

`faults.txt`:

- **http**: for each route (`PATCH`, `GET $value`, `GET` of the property, `DELETE`) the valid request and the inputs that
  differ by one in the path: an unknown entity set, an entity set without a key, a malformed key, a key with
  `partitionid`, a navigation property, a column that is not a file or image column, an unknown column, a `$`-segment, a
  record that does not exist, a file of a `new_f4elastic` row; for the upload, no
  file name, the file name in the query (ASCII and not), a non-ASCII `x-ms-file-name` header, a JSON body, a body over
  128 MB announced by `Content-Length`, a file over the column's maximum size, a transfer mode that is not `chunked`, an
  image that is not an image; for the chunked upload, the start (`chunked` in either case, no file name, with a body), then
  chunks with no, a malformed or an inconsistent `Content-Range`, a chunk over 4 MB, a body shorter or longer than
  announced, the session of another record, column or user, a session token that does not exist, a gap, an overlap and
  another total; for `$value`, query options, `size` values, empty columns, an image without a full image and `Range`
  values (one range, reversed, another unit, a suffix, several ranges, past the end, on an empty file, on an image); for
  `/Image/download.aspx`, `Full` values, `Entity` in upper case, an unknown entity, a column that is not an image column, an
  image id no record holds, a malformed id, no `Id`, no `Entity`; for `DELETE`, empty columns.
  Each case as the administrator, a member with the privileges, a member without the privileges and the non-member
  (`=== as … ===`), on rows made again for each caller, with the stored rows after the caller's cases.
- **batch**: `PATCH` of a file, the start of a chunked upload, `GET $value`, `GET` of the property and `DELETE`, each alone
  in a change set, `PATCH` and `DELETE` in a change set followed by a POST with an invalid value, and each as a batch
  request outside a change set: the batch answer and the stored rows.
- **organization service**: through the organization service's SDK member, the five file block messages and
  `RetrieveAsync` of the thumbnail under the migration lock (`=== under the migration lock ===`), then the same and
  InitializeFileBlocksUpload and InitializeFileBlocksDownload of a `new_f4elastic` row in an open change set (`=== in a
  change set ===`); each outcome on one line, then the stored rows (the change set is not committed).

`answers.txt`, the stored rows after each case:

- **upload**: `PATCH` of a file and of an image; a chunked upload in three chunks with `mimetype` on the last.
- **$value**: the name, extension and `mimetype` combinations a file is uploaded with and what `$value` answers for each
  (with `Range` values); an empty file; the thumbnail and the full image of a PNG and of a JPEG, with `Range` values; the
  full image of an image without one.
- **property**: the property of a file, of an image (a PNG and a JPEG), of an empty file column and of an empty image
  column.
- **a secured image column**: `$value` (the thumbnail and `size=full`), the property and `/Image/download.aspx` (the
  thumbnail and `Full=true`) of a column marked secured, as the member with the privileges and as the administrator.
- **/Image/download.aspx**: the thumbnail and the full image of a PNG and of a JPEG, `Full=false`, and `Full=true` with no
  full image.
- **delete**: `DELETE` of a file, of an image, and of the file again.

## Findings

- **The typed requests as the routes build them.** `request.Parameters` holds every parameter of the constructor, in the
  constructor's order, null or 0 until set: InitializeFileBlocksUpload `Target`, `FileName`, `FileAttributeName`;
  UploadBlock `BlockId`, `BlockData`, `FileContinuationToken`; CommitFileBlocksUpload `FileName`, `MimeType`, `BlockList`,
  `FileContinuationToken`; InitializeFileBlocksDownload `Target`, `FileAttributeName`; DownloadBlock `Offset` and
  `BlockLength` (`Int64`, 0 until set), `FileContinuationToken`. `Retrieve` holds `Target`, `ColumnSet`, then `partitionId`
  when given; `Update` `Target`, then `partitionId`. `SdkMessages.ToModel` keeps that order and those values (`Byte[]`,
  `String[]`, `Int64`).
- **The request type a step does not see.** Each of the five messages run through the pipeline's model entry with a model
  request and through the SDK member gave the same dumps at 10, 20 and 40, webhook body and queued context
  (CommitFileBlocksUpload with the dumps of the `Update` it runs).
- **The model answers.** InitializeFileBlocksUpload `FileContinuationToken` (`String`); UploadBlock none;
  CommitFileBlocksUpload `FileId` (`Guid`), `FileSizeInBytes` (`Int64`); InitializeFileBlocksDownload
  `FileContinuationToken` (`String`), `FileSizeInBytes` (`Int64`), `FileName` (`String`), `IsChunkingSupported`
  (`Boolean`); DownloadBlock `Data` (`Byte[]`); `Retrieve` a file column as `Guid` and an image column as `Byte[]`. An output
  a step at 40 sets shows in the model answer as set.
- **The thumbnail.** `RetrieveAsync` of the image column and the model `Retrieve` give the same attributes and types, the
  same 404 for a record that does not exist and the same 400 for an unknown column.
- **The routes in a `$batch`.** In a change set, `PATCH` and `DELETE` of a column are refused with 400 ("… cannot run in a
  change set: only record writes, $ref and actions can.") and `GET` with 400 ("A GET request is not allowed in a change
  set."); outside a change set each runs.
- **Class time**: about 43 s of test time on SQL Server when the class runs alone (`Contexts_are_todays` 30 s, most of it
  the upload of more than one block, `Steps_are_todays` 7 s, `Faults_are_todays` 2 to 3 s, `Answers_are_todays` 1 s); about
  14 s on PostgreSQL. No case uses an own database.

## Divergences

The outcome on today's code (each caller's outcome is in `faults.txt`):

- **A file's bytes in a `$batch` answer.** `GET $value` as a batch request outside a change set answers 200 with the
  file's bytes read as UTF-8 text: a 600-byte file comes back as 1,186 bytes (`faults.txt`, section `batch`) (#437).
- **The migration lock.** Under the migration lock, InitializeFileBlocksDownload and DownloadBlock are refused with 503
  like the upload messages, while `RetrieveAsync` of the thumbnail runs (`faults.txt`, section `organization service`).
- **DownloadBlock in a change set.** After an upload committed in an open change set, InitializeFileBlocksDownload
  answers and DownloadBlock answers 404 (`fileattachment With Id = … Does Not Exist`) (`faults.txt`, section
  `organization service`).
- **Query options and parameter case.** `$select` on `$value` and on the property is accepted; `size=FULL` is accepted;
  `/Image/download.aspx` accepts `Full=True` and refuses `Entity` in upper case with 400.
- **The size limit.** A body announced over 128 MB by `Content-Length` is answered 413 from the header alone.
- **File names.** A non-ASCII `x-ms-file-name` header is refused even when the query holds a name; a non-ASCII name in the
  query is accepted.
- **Ranges on an empty file.** `Range: bytes=0-` answers 200 with no body; `Range: bytes=1-` answers 400.

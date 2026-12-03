# File message golden dumps (S.2f4)

What `tests/Xrmd.Integration.Tests/FileMessageProbeTests.cs` saw of the six file messages (`InitializeFileBlocksUpload`,
`UploadBlock`, `CommitFileBlocksUpload`, `DeleteFile`, `InitializeFileBlocksDownload`, `DownloadBlock`) through each door, of
the steps around them, and of the direct callers of `FileColumnService`. They were captured on the code before the file
messages leave the SDK bridge (`CoreSdkMessages`) and run on the server's model (plan S.2f4, Task 1; items 1, 2, 3 and 5 of
the plan's Review Focus). Later tasks keep these files byte-identical. The same write-if-missing rule applies as in the
other golden directories: a missing file is written once and the test fails, and an existing file is never rewritten.
`.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with two tables, made once
if missing and never deleted (their names are fixed):

- `new_f4files`: user-owned, primary name `new_name`, the file column `new_doc` (`MaxSizeInKB` 1), the primary image
  `new_pic` (`CanStoreFullImage` true, `MaxSizeInKB` 64) and the text column `new_text`.
- `new_f4elastic`: elastic, primary name `new_name`, the file column `new_doc`; its rows are stored with the partition
  `f4-partition`.

A second user (`Fixed(98)`, its object id `Fixed(99)`, with a security role giving `prvReadnew_f4files` at the organization depth) is made once if
missing and kept: it opens the sessions of the "token of another user" cases, and the Admin cases write it as the row's
`modifiedby`. `maxuploadfilesize` is set to 5,242,880 bytes at the start of each test, so the organization's limit never
decides a case, and set back to its previous value at the end.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000000f4{n:D3}` (the `f4` range, used by no earlier probe): the second user 098 and
099; `doors.txt` 200 to 298 (and the migration run 299); `steps.txt` 300 to 399; `messages.txt` 400 to 599 (it uses 400 to
514). Tests that write no golden have ranges of their own: `Members_run_on_the_model` (Task 2) 600 to 619, and the tests of
Task 3 620 to 659 (`File_messages_left_the_bridge` from 620, `File_parameters_are_read_on_the_model` from 630,
`Inner_update_runs_on_the_model` from 640, `Model_caller_gets_model_responses` from 650). Ids are given in the order the cases
run, and a test that runs past the end of its range fails.

**Every case starts from the same state.** Before a case, the rows of its ids are deleted through the service (notes and
`new_f4files` rows, so their files go as for any caller), the `new_f4elastic` rows in SQL, then, in SQL, the upload and
download sessions and every `fileattachment` row of those ids left. Once the deletion queue is idle, the blobs of those files,
the staging folders of the ids and their orphan records are deleted from the store. Steps a case registers are removed in a
`finally`; the rows of all the test's ids are deleted the same way at its end.

The bytes are fixed: `RowKit.ImageBytes` (a 300 x 200 PNG of 766 bytes), a 600-byte file and a 1,500-byte file (over
`new_doc`'s 1 KB). Block ids are the base64 of `f4-block-00`, `f4-block-01`, and so on.

### Normalisation

Ids are written by role (`kit.Name`): the fixed ids by their role and number (`{a:row 405}`, `{a:elastic row 304}`, `{a:note
459}`), `{unknown}` for `CoreScenarioKit.UnknownId`, `{user}` for the caller; every other id (a file id, an image id, a
`fileattachment` id) is numbered `{idN}` in first-seen order over the file. Dates are `{date}`; a `_timestamp` column is
`{volatile}`; `versionnumber` is `{rowversion}`; an object type code is `{otc}`; a stored thumbnail is `Thumbnail:[True]`. A
continuation token (a response's `FileContinuationToken`, a dump's, the Web API's `sessiontoken` in a `Location` header) is
`{token}` and never written. An elastic session token in a dump (`x-ms-session-token`) is written `0:{version}`. Bytes (a
blob, a `DownloadBlock`'s `Data`, a Web API body, a dumped byte array over 32 bytes) are written as their length and SHA-256.
The plug-in's identity tokens in a dump are numbered `@1`, `@2`... in first-seen order per dump. No run id, token or
timestamp reaches a file.

## Files

Per case a line `{door} {case}:`, then:

- `arranged:` the state the case starts from: each row of the case's ids (`new_name`, `new_doc`, `new_doc_name`, `new_pic`,
  `new_picid`, `new_pic_timestamp`, `new_text`; `annotation` `subject`, `filename`, `mimetype`, `filesize`, `isdocument`), its
  `fileattachment` rows (every column, by name) and its open sessions (kind, caller, `table.column`, file name, number of
  blocks staged);
- each call: the response (`CoreDump.ValueText` of the typed response: its CLR type, `ResponseName` and every result) or the
  fault (type, error code, HTTP status, message), then `caller's request: unchanged` (or the request as it is after the call)
  for the doors that hand a request object;
- `after the commit:` the same rows, `fileattachment` rows and sessions;
- `after the deletion queue is idle:` each file seen in the case and whether the store still holds its blob (length and
  hash), the number of other blobs of the case left, and the number of staging folders of the case's sessions left with
  their blocks.

The doors: `service` is the organization service as the administrator; `soap` its SOAP endpoint (an `Execute` envelope);
`webapi` the Web API's actions as the administrator, and `webapi files` its file routes; `boundary`
`CoreSdkBoundary.ExecuteCoreAsync` with the host's `IPipelineCore` and the SDK nested delegate a plug-in's service gets, in a
transaction that is committed or rolled back after the calls (`fileattachment rows of the case in the transaction` lists
what the transaction saw); `model` `IPipelineCore.ExecuteCoreAsync` with model requests and a model nested delegate, as a
model caller without a mirror; `member` a public member of `FileColumnService` called directly; `admin` the migration
files phase and verification phase, run as `MigrationSharingFilesPhaseTests` and `MigrationVerificationTests` drive them
(a run row in `meta.migration_run`, deleted after the case).

| File | Test | What it holds |
| --- | --- | --- |
| `messages.txt` | `File_messages_are_todays` | Review Focus 1: every parameter a caller gets wrong, for each message, through the service; the cases without a nested delegate and with server values through the boundary. |
| `doors.txt` | `File_doors_are_todays` | Review Focus 2 and 5: the upload, download and delete of a file and of an image through each door; the Web API file routes and `/Image/download.aspx`; `FindImageRecordAsync`; the Admin files phase and its verification; the sweep with and without a `fileattachment` table. |
| `steps.txt` | `File_steps_are_todays` | Review Focus 3: `ContextDumpPlugin` dumps at stages 20 and 40 of CommitFileBlocksUpload, of DeleteFile and of their inner Update; a commit and a delete on an elastic row stored with a partition; the inner Update refused by a stage-20 step. |

### What each case changes

`messages.txt` (each message's success case first, then one case per parameter; a "which check comes first" case sends two
faults at once, so the fault it gets shows which check runs first):

- **InitializeFileBlocksUpload** of a file and of an image: a session opened (no row written). **Target** missing, an
  `Entity`, a string: 400 `0x80040203` "missing or not a EntityReference"; **without a table** and **of an unknown table**:
  400 "was not found in the MetadataCache"; **an unknown id**: 404 `0x80040217`. **FileAttributeName** missing or a
  number: 400 "Attribute '' not found"; **a column that is no file column** (`new_text`): 400 "is not a file or image
  column"; **an unknown column**: 400 "not found". **FileName** missing, empty or a number: 400 "Required parameter
  'FileName' is missing."; **over the length** (256): 400 "at most 255". Which comes first: the unknown id before the
  column's kind; the column's kind before an empty FileName; the unknown id before an empty FileName.
- **UploadBlock** of a block: the block staged (`staging folders left: 1, blocks 1`; the open session is deleted after the
  case). **1,500 bytes** (over `new_doc`'s 1 KB): 400 `0x80044A02`, the session ended, no block left. **The token**
  missing, unknown, of another user, of a download, a number: the same 400 "The file continuation token is not valid".
  **BlockId** missing: 400 "missing"; **not base64**: 400 "is not a valid Base64 string". **BlockData** missing or a
  string: 400 "missing or not a Byte[]". Which comes first: BlockData before an unknown token; BlockData before a missing
  BlockId.
- **CommitFileBlocksUpload** of a file: the file id and size, the column and `_name` written, the `fileattachment` row, the
  session ended. **The token** missing, unknown, of another user, of a download: 400, the same text. **BlockList** missing
  or a string: 400 "missing or not a String[]"; **naming an unknown block**, **a block twice**, **leaving a block out**:
  400 naming the fault, the session kept. **FileName** missing, empty, over the length; **MimeType** missing or a number:
  400 "is missing". Which comes first: BlockList before an unknown token; MimeType before an unknown token; FileName before
  MimeType; an unknown token before an unknown block in BlockList.
- **DeleteFile** of the file of a row: the column cleared, the `fileattachment` row and (after the commit) the blob gone.
  **FileId** missing, a string, a string naming the file of a row: 400 "missing or not a Guid"; **unknown**: 404
  `0x80040217` "fileattachment With Id = … Does Not Exist"; **a note body's file**: 400 naming the Update to make, the body
  kept.
- **InitializeFileBlocksDownload** of a file: its file name and size, a download session opened. **Target** and
  **FileAttributeName** as for the upload (same texts); **an empty image column** and **an empty file column**: 404 "has no
  image" / "has no file". Which comes first: the unknown id before the column's kind.
- **DownloadBlock** of the whole file (`Offset` 0 and `BlockLength` 600, as `long`): 600 bytes. **Offset an int** and **a
  long** (100): the same 500 bytes left; **a string** or missing: 400 "missing or not a number"; **negative**:
  400 "is negative"; **at the end** (600 of 600) and **past the end** (601): 400 "is past the end of the file".
  **BlockLength an int** (100): 100 bytes; **a string** or missing: 400 "missing or not a number"; **0** and **over 4 MB**:
  400 "is not valid: … 1 to 4194304 bytes"; **past the end** (400 from offset 500): the 100 bytes left. **The token**
  missing, unknown, of another user, of an upload: 400, the same text. Which comes first: a missing Offset before a missing
  BlockLength; a missing Offset before an unknown token; a missing BlockLength before an unknown token; an unknown token
  before a negative Offset; a negative Offset before a BlockLength of 0.
- **Each message named in lowercase** (`initializefileblocksupload`, …): the same response as its canonical name.
- **boundary**, each in a transaction rolled back after the call: **CommitFileBlocksUpload without a nested delegate**:
  `InvalidOperationException` "writes a record through the pipeline"; **without BlockList** too: the BlockList fault comes
  first; **with an unknown token**, **without FileName** or **without MimeType** too: the nested-delegate fault comes first. **With a nested
  delegate**: the commit's response; the `fileattachment` row seen in the transaction; after the rollback, the row
  unchanged and the session still open. **DeleteFile without a nested delegate** (of an unknown id and of the file of a
  row): the nested-delegate fault; **without FileId** too: the FileId fault comes first. **InitializeFileBlocksUpload,
  CommitFileBlocksUpload and DownloadBlock with server values**, and **NoSuchMessage with server values**:
  `InvalidOperationException` "Server values are written on a Create only", before a missing Target and before a missing
  nested delegate. **NoSuchMessage** without server values: `NotSupportedException` "is not supported yet".
  **InitializeFileBlocksUpload of a file**: its response; after the rollback, no session.

`doors.txt` (each door: the upload of a file and of an image (Initialize, two UploadBlocks, Commit), the download of a file
and of a full image (Initialize, one DownloadBlock), DeleteFile of a file and of a full image):

- **service**, **soap**, **webapi** (the actions), **boundary committed** and **model** leave the same rows, sessions and
  blobs. Their responses differ only in form: SOAP hands no request object (no `caller's request` line); the Web API's
  DeleteFile answers 204 with no body; the model door answers model responses (`Response`, `Name`, `ParameterBag`) with the
  same values.
- **boundary rolled back**: the upload leaves no row, session or `fileattachment` row; the blob the commit wrote is deleted
  after the rollback, but the two staged blocks stay in the store (`staging folders left: 1, blocks 2`) until the sweep;
  the download leaves no session; DeleteFile leaves the column, its row and its blob as they were.
- **webapi files**: a chunked `PATCH` (start, two chunks) of a file and of an image; `GET …/$value` of a file and
  `$value?size=full` of an image (headers and body); `DELETE` of the file column and of the image column (204, the column
  cleared, the blob gone). `/Image/download.aspx` of the current image: 200, the thumbnail and the full image; **of a
  replaced image id**: 404 for both; **of an unknown image id**: 404; **of a column that is no image column** and **of an
  unknown table**: 400.
- **member FindImageRecordAsync**: the row of the current image id; null for a replaced and for an unknown image id; 400
  `0x80040203` "is not an image column" for a file column, a text column and an unknown column; 400 "was not found in the
  MetadataCache" for an unknown table.
- **admin**: each case sets the row's `modifiedon` (2020-01-02 03:04:05 UTC) and `modifiedby` (the second user) in SQL
  after its arrangement, and writes after the phases whether they were kept (`ImportRecordWriter.KeepModifiedAsync`): they
  are kept in every case, the files phase's uploads and image updates included.
- **admin files phase**: the file and the image of a row written from the package, no issue; **a file over new_doc's
  MaxSizeInKB**: an issue `0x80044a02` for the file, the image written; **over a row that already has a file and an
  image**: both replaced, the previous blobs deleted. **Then its verification**: the table counts, no error. **Verification
  of a row whose file and image are the package's**: no error; **whose file differs** (500 bytes stored, 600 in the
  package): `verify-file-mismatch`; **without its file and image**: `verify-file-missing` for each.
- **member SweepAsync** at a fixed time and 25 hours later, on the store seen through a wrapper that lists only the case's
  keys (the sweep 25 hours later still deletes every expired session of the shared database, as `FileUploadTests`' sweep
  does): **with a `fileattachment` table**, an orphan blob and an orphan staging folder are recorded on the first sweep and
  deleted on the second, a row's blob is kept; **without a `fileattachment` table** (see Step 1), the row's blob is taken
  for an orphan too and deleted on the second sweep.

`steps.txt` (`ContextDumpPlugin` registered at stages 20 and 40 of the file message and of Update on the table, rank 2; per
dump: `Depth`, `MessageName`, `Stage`, `PrimaryEntityName`, `PrimaryEntityId`, `InputParameters`, `OutputParameters`, and
the `Depth`, `MessageName`, `Stage`, `PrimaryEntityName` and `InputParameters` of `ParentContext`):

- **CommitFileBlocksUpload** of a file (the inner Update's Target `new_doc` the file id) and of an image (`new_pic` the
  image's bytes), **DeleteFile** of a file and of a full image (the column null): four dumps in this order: the message at
  20, Update at 20, Update at 40, the message at 40. The inner Update runs at depth 2; its `ParentContext` is the file
  message's context at depth 1.
- **The same on a `new_f4elastic` row stored with a partition**: the inner Update carries `partitionId`, and its stage-40
  `OutputParameters` hold `x-ms-session-token`.
- **A ThrowPlugin on Update at stage 20** for a commit of a file, a commit of an image and a DeleteFile: 400 `0x80040265`
  with the plug-in's text; no dump is left (they roll back with the transaction); the row and its `fileattachment` row as
  they were; the upload session still open with its two staged blocks.

## Step 1 (checked before the probes)

- **The store's definition and its SDK view agree.** For `new_f4files`, `new_f4elastic`, `annotation`,
  `activitymimeattachment` and `fileattachment`, the store's `TableDefinition` and its `SdkView()` agree on `LogicalName`,
  the primary id name, `ObjectTypeCode`, the column names in order, which columns are file or image columns
  (`IsFileOrImage`), and, for each image and file column, its image or file properties (`IsPrimaryImage`,
  `CanStoreFullImage`, `MaxSizeInKB`). For every object type code stored, `GetEntityByObjectTypeCode(c)?.LogicalName` and
  `GetTableByObjectTypeCode(c)?.LogicalName` are the same (88 codes). No difference was found.
- **What the mirror reads in** for each value of Review Focus 1: a `byte[]` stays a `byte[]`, a `string[]` a `string[]`, an
  `int` an `Int32`, a `long` an `Int64`; an `Entity` becomes a model record and an `EntityReference` without a table a model
  reference with a null table name. Written out again, each gets back its SDK type. No value is read as another type.
- **Each case does what its line says** on today's code (above).
- **One arrangement of the Review Focus cannot be made through the public surface**: an organization without a
  `fileattachment` table (it is a system table, which no public call drops). The sweep case without it gives
  `FileColumnService` a metadata store that answers null for that table (a test proxy over the host's store), with the
  host's file store and its own factory. The proxy hides the table from the by-name lookups only (`GetTable`, and so
  `GetEntity`, which is what the sweep reads); `GetAllTables` and the lookups by object type code still return it, so a
  sweep that read the table another way would change this golden. The dumps of the refused inner Update cannot be read after the call: the stage-20
  step that refuses rolls back the transaction that holds them, so those cases pin the fault, the rows, the session and the
  blobs only.

## What today's code shows (recorded as it is)

- Parameters are read in the order the message takes them, and the nested `RecordUpdate` is checked after the parameters
  read before it: UploadBlock reads BlockData before BlockId and before the token; DownloadBlock reads Offset and BlockLength
  before the token, and checks the token before their values; CommitFileBlocksUpload reads BlockList, then checks the
  nested delegate, then FileName, MimeType and the token, then the blocks named; DeleteFile reads FileId before the nested
  delegate. Server values are refused before anything else, an unknown message name included.
- A `Target` that is an `Entity` or a string reaches the core and is refused with "missing or not a EntityReference"; a
  number given for a string parameter is read as missing.
- `DownloadBlock` with an `Offset` equal to the file size is refused (already documented in `docs/files-and-images.md`);
  a `BlockLength` past the end returns the bytes left.
- The staged blocks of an upload whose transaction rolls back stay in the store until the sweep; a commit whose inner
  Update is refused keeps the session open with its blocks.
- The inner Update of a commit or a delete reports, in its `ParentContext`, the file message's context with `Stage` 0.
- The Admin files phase records a file over its column's `MaxSizeInKB` as an issue and writes the row's other files.

## Differences found (Decision 7)

- **`ParentContext.Stage` of the inner Update** is 0, the stage of the parent context the core's nested delegate copies.
  What Dataverse reports there is not verified (it may be 30, the main operation); the same copy serves every message whose
  core runs a nested request, so it is not a trait of the file messages. Pinned as it is.
- **The sweep without a `fileattachment` table** takes every file blob for an orphan. The arrangement is not reachable
  through the public surface (above); pinned as it is.
- No other difference from Dataverse was found that `docs/known-issues.md` or `docs/files-and-images.md` does not already
  list.

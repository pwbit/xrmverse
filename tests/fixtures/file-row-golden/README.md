# File row golden dumps (S.2f3)

What `tests/Xrmd.Integration.Tests/FileRowProbeTests.cs` saw of the file rows: the image and file values a Create or an Update
writes, the files a Delete, a dropped column and a dropped table take, the note and email attachment bodies, and the file
messages that share their helpers (CommitFileBlocksUpload, DeleteFile, InitializeFileBlocksDownload). They were captured on
the code before `FileColumnService`'s row members, `AnnotationBodies` and `AttachmentBodies` move from the Dataverse SDK
types onto the server's model (plan S.2f3, Task 1; items 1 to 5 of the plan's Review Focus). Later tasks keep these files
byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is written once
and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this
directory.

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with three tables, made once
if missing and never deleted (their names are fixed):

- `new_f3files`: user-owned, with notes, primary name `new_name`, the file column `new_doc` (`MaxSizeInKB` 1), the primary
  image `new_pic` (`CanStoreFullImage` true, `MaxSizeInKB` 64) and the image `new_icon` (not primary, `CanStoreFullImage`
  false, `MaxSizeInKB` 32, under the 70 KB image below). `new_doc` is made again at the start of a test when an earlier run
  dropped it (the last case of `rows.txt` drops it), and `new_icon` when an earlier table has another `MaxSizeInKB`.
- `new_f3plain`: user-owned, primary name `new_name`, no file or image column.
- `new_f3thumb`: user-owned, primary name `new_name`, the primary image `new_pic` with `CanStoreFullImage` false, so a
  Create of its primary image keeps no full image.

A third table, `new_f3drop` (a file column `new_doc`), is made by the case that drops it (and dropped first if a failed run
left it).

Fixed ids are `d0d0d0d0-0000-4000-8000-0000000f3{n:D3}` (the `f3` range, used by no earlier probe): `rows.txt` 1xx,
`bodies.txt` 2xx, `messages.txt` 3xx, given in the order the cases run. The sender of the send case (290), its object id
(291), its SMTP profile (292) and the contact it writes to (293) are made once if missing and kept. `Bodies_read_the_model`
(Task 2) writes the bodies of 294 (a note) and 295 (an attachment) in a transaction it rolls back; it writes no golden file
and checks that each `fileattachment` value it expects is one `bodies.txt` holds.

**Every case starts from the same state.** Before a case, the rows of its ids are deleted through the service (so their
cascades run as for any caller: attachments, notes, emails, `new_f3files`, `new_f3plain`, `new_f3thumb`, `new_f3drop`,
accounts, contacts), then, in SQL, their send jobs, upload and download sessions and every `fileattachment` row of them left; the blobs of those
files are deleted from the store once the deletion queue is idle. The rows of all the test's ids are deleted the same way
at its end.

The images are fixed bytes, so no file depends on an encoder:

- the image: `RowKit.ImageBytes`, a 300 x 200 PNG of 766 bytes (red, with a blue top-right quarter);
- a 70 KB image (71,680 bytes, over `new_pic`'s 64 KB): the same PNG with a `tEXt` chunk of padding after its header, built
  byte by byte with its CRC;
- 16 bytes that are no image, and 70 KB of zeros (over the limit and no image).

### Normalisation

Ids are written by role (`kit.Name`): the fixed ids by their role and number (`{a:row 105}`, `{a:note 146}`, `{a:account
149}`, `{a:email 246}`, `{a:attachment 247}`), `{unknown}` for `CoreScenarioKit.UnknownId`; every other id (a
`fileattachment` id, an image id, a file id) is numbered `{idN}` in first-seen order over the file. Dates from 2024 on are
`{date}`; a `_timestamp` column (an image's UTC ticks) is `{volatile}`; `versionnumber` is `{rowversion}`; the object type
code of a custom table is `Int32:{otc}`. A stored thumbnail is written as its format, size and the colours of four pixels
(as `core-row-golden` writes it), a blob as its length and SHA-256, a note or attachment body in a Retrieve answer as the
length and SHA-256 of its bytes. The continuation token of InitializeFileBlocksDownload is left out (it changes with every
call). No run id, token or timestamp reaches a file.

## Files

Per case a line `{door} {case}:` (`service` is the organization service as the administrator, `webapi` the Web API as the
administrator, `boundary` `CoreSdkBoundary.ExecuteCoreAsync` with the host's `IPipelineCore`, what a plug-in calls), then:

- `arranged:` the state the case starts from, when it arranges rows;
- the response (its CLR type, `ResponseName` and results) or the fault (type, error code, HTTP status, message); for the Web
  API the status and the JSON body;
- `after the commit:` each row of the case's ids (the columns below; a column the table no longer has is `(no column)`)
  and its `fileattachment` rows (every column, by name);
- `after the deletion queue is idle:` each file seen in the case (arranged, written, or in the transaction of a boundary
  case) and whether the file store still holds its blob, with its length and hash.

The blobs are read only once the deletion queue is idle, never straight after the commit: the host drains the queue
concurrently, so a read right after the commit could see a blob that is about to be deleted, or not, from one run to the
next.

The columns written of a row: `new_f3files` `new_name`, `new_doc`, `new_doc_name`, `new_pic`, `new_picid`,
`new_pic_timestamp`, `new_icon`, `new_iconid`, `new_icon_timestamp`; `new_f3plain` `new_name`; `new_f3thumb` `new_name`,
`new_pic`, `new_picid`, `new_pic_timestamp`; `new_f3drop` `new_name`, `new_doc`, `new_doc_name`; `account` `name`;
`annotation` `subject`, `objectid`, `filename`, `mimetype`, `filesize`, `isdocument`; `activitymimeattachment` `subject`,
`objectid`, `filename`, `mimetype`, `filesize`, `attachmentnumber`; `email` `subject`, `attachmentcount`, `statecode`,
`statuscode`.

| File | Test | What it holds |
| --- | --- | --- |
| `rows.txt` | `File_rows_are_todays` | Review Focus 1 to 3: the image and file values of a Create and an Update, through the service and the Web API; a commit over a previous file; the deletes; the boundary in a transaction rolled back; the dropped column and table. |
| `bodies.txt` | `File_bodies_are_todays` | Review Focus 4: the note and attachment bodies through the service, and the send of an email with three attachments. |
| `messages.txt` | `File_messages_are_todays` | Review Focus 5: the file messages through the service. |

### What each case changes

`rows.txt` (each Create and Update case through the service, then the same through the Web API: `POST` with the id in the
body and the image as base64, `PATCH`, `DELETE`):

- **Create with the primary image**: the thumbnail, image id and timestamp, the full image's `fileattachment` row (named
  `new_pic.png`, `image/png`) and blob. **A non-primary image** (`new_icon`): 400 `0x80090487`, nothing written; **a
  non-primary image over its MaxSizeInKB that is no image** (70 KB on `new_icon`'s 32 KB): the same fault, so the
  non-primary check comes before the size. **An image over MaxSizeInKB** and **bytes over MaxSizeInKB that are no image**:
  400 `0x80072553` "too large", so the size comes before the format. **The primary image of new_f3thumb**: the thumbnail,
  image id and timestamp, no `fileattachment` row and no blob (full image not kept). **Bytes that are no image**: 400
  `0x80072553` "could not be processed". **An image column sent a string**: 400 `0x80040203` from the column type check (the
  service) or the Web API's conversion. **The image null**: a row with no image.
- **Update setting the non-primary image**: its thumbnail, id and timestamp, no `fileattachment` row (full image not kept).
  **Setting it to bytes over its MaxSizeInKB that are no image**: 400 `0x80072553` "too large", the row unchanged (the size
  comes before the format on Update too).
  **Setting the primary image** on a row without one. **Replacing the image**: a new image id, the previous full image's row
  gone and its blob deleted. **Clearing the image** (and **the non-primary image**): thumbnail, id and timestamp null, the
  full image released. **An image over MaxSizeInKB**, **bytes that are no image** and **a string** on a row with an image:
  the fault, the image kept.
- **Update clearing the file**: `new_doc` and `new_doc_name` null, the row and (once the queue is idle) the blob gone;
  **of a row without one**: nothing released; **the file and the image together**: both released. **A file id in the file
  column** (Update, with and without the image cleared in the same Update, and Create): 400 `0x80040203` (ruling F4),
  nothing changed.
- **CommitFileBlocksUpload over a previous file** (service only): the new file id and name, the previous file released.
- **Delete of a row with a file, a full image and a note with a body**: every `fileattachment` row and blob of the row and of
  its note gone. **Delete of an account whose note has a body**: the note goes by cascade with its body. **Delete of a row
  of a table without file or image columns**: the row only.
- **boundary**, in a transaction rolled back after the calls: a Create with an image, and an Update clearing the file and
  replacing the image of an arranged row (the files the transaction saw are listed; after the rollback the arranged row,
  its rows and blobs are as before and the two blobs written in the transaction are deleted); a Delete of a row with a
  file, a full image and a note with a body (rows and blobs kept).
- **DeleteAttribute of new_doc**: the file's row and blob gone, the image kept, the columns `new_doc` and `new_doc_name`
  gone. **DeleteEntity of new_f3drop**: its files' rows and blobs gone with the table.

`bodies.txt` (on an account's note, and on an email's attachment):

- **Create with a body** (with a file name: MIME type from its extension; with a MIME type and no file name; with neither:
  `application/octet-stream`; an attachment with a MIME type and a file name), **Update replacing the body** (the previous
  row and blob released), **renaming** (the file name only, then the file name and the MIME type, copied to the body's
  row), **clearing the body** (`filesize` 0, `isdocument` false, the row and blob released), **Retrieve of the body**.
- **A body that is not base64**: 400 `0x80040203`. **A body over `maxuploadfilesize`** (set to 10 bytes for the case and
  set back after it; Create, and Update of a note): 400 `0x80044A02`, the stored body kept.
- **A read over `Files:MaxNoteBodyBytesPerRead`** as the host configures it (67,108,864 bytes by default): the body's
  `filesizeinbytes` set in SQL one byte over it; a Retrieve (and, for a note, a RetrieveMultiple of the account's notes):
  400 naming the total and the cap, no blob read.
- **SendEmail of an email with three attachments**, its send job run as the worker runs it with a recording provider: the
  attachments of the message sent in `attachmentnumber` order (`zeta.txt` before `alpha.bin`), with the stored MIME type,
  or, for `gamma.csv` whose MIME type was cleared in SQL, the one of its extension (`text/csv`); the email Sent.

`messages.txt`:

- **CommitFileBlocksUpload of a file**: the response (file id and size), the column and `_name`, the `fileattachment` row
  (the commit's file name and MIME type). **UploadBlock of a file over MaxSizeInKB**: 400 `0x80044A02` at the block that
  crosses it, nothing written. **Of an image** (full image kept): the image id is the file id, the full image's row carries
  the commit's file name and MIME type; **over a previous image**: the previous one released; **full image not kept**
  (`new_icon`): thumbnail and companions, no row. **Bytes that are no image** in an image column: 400 `0x80072553`.
- **DeleteFile of a file** and **of a full image**: the column cleared (the image's thumbnail, id and timestamp too), the
  row and blob gone. **Of the id of an image without its full image**: 404 (no `fileattachment` row; documented in
  `docs/files-and-images.md`). **Of a note body** and **of an attachment body**: 400 naming the Update to make, the body
  kept. **Of an unknown id**: 404.
- **InitializeFileBlocksDownload of an empty image**: 404 "has no image"; **of an image without its full image**: 404 "No
  FileAttachment records found…"; **of a full image**: its file name and size.

## Step 1 (checked before the probes)

- **The store's definition and its SDK view agree.** For `new_f3files`, `new_f3plain`, `annotation`,
  `activitymimeattachment`, `email` and `fileattachment`, the store's `TableDefinition` and `GetEntity` (its cached
  `SdkView()`, the same instance) agree on `LogicalName`, `PrimaryIdAttribute`, `ObjectTypeCode`,
  `SystemAttributes.PrimaryIdName`, the column names in order, which columns are file or image columns, and, for each
  image, `IsPrimaryImage`, `CanStoreFullImage` and `MaxSizeInKB` (for each file, `MaxSizeInKB`); `IsPermanentTarget`
  answers the same for both. The values: `new_pic` primary, full image kept, 64; `new_icon` not primary, not kept, the
  `MaxSizeInKB` it was made with (stored as given); `new_doc` 1. The table the core hands the file helpers is the store's own instance:
  `ValidateRecord` and `DeleteRecordAsync` take it from `TableOf`, which is `store.GetTable`, and `GetEntity(name)` is
  `GetTable(name)?.SdkView()`. No difference was found. `new_f3thumb`, added in Task 1's fix round, was compared with its
  SDK view the same way in Task 2 (`new_pic` primary, full image not kept, `MaxSizeInKB` 10240, the default): no difference.
- **An image column sent a string, and a file column sent an id by a plain Update** are refused by the column checks
  before any file helper runs: through the service by `EntityValidator` (400 `0x80040203` "expects a value of type
  Byte[], got String"; "File column new_doc can only be set with the file upload messages."), through the Web API by its
  conversion (400 `0x80040203` "Cannot convert the literal …"; "Property 'new_doc' … cannot be written."). Each has a case.
- **Two arrangements of the Review Focus cannot be made through the public surface today**: a table whose image has no
  companion column, and a commit of a file column with no `_name` column. Every file or image column gets its companions
  when it is created (`CreateEntity`, `CreateAttribute`), a companion cannot be dropped on its own (it is a system column
  of the table), and no seeded table has an image or file column. The helpers' guards for them (`SetCompanion`, the `_name`
  check) are kept by Tasks 2 and 3 as they are; no case pins them.
- **Each case does what its line says** on today's code (above). The service and the Web API leave the same rows and blobs
  in every case of `rows.txt` that both run; only the texts of their faults differ where noted.

## What today's code shows (recorded as it is)

- The checks of an image value come in this order: a non-primary image on Create, then the size, then the format. The
  non-primary fault wins over bytes that are both over the column's limit and no image; the size fault wins over bytes
  that are over the limit and no image, on Create and on Update.
- A full image set with a byte[] is named after its column with the extension of its type (`new_pic.png`); one set by a
  commit keeps the commit's file name and MIME type.
- Released files lose their `fileattachment` row in the transaction and their blob after the commit, by the deletion queue;
  a blob written in a transaction that rolls back is deleted.
- Renaming a note or an attachment copies the new file name (and MIME type, when sent) to the body's row; a file name sent
  alone keeps the stored MIME type (`renamed.csv` stays `text/plain`). Clearing a body keeps the note's `filename` and
  `mimetype`.
- The send reads the attachments in `attachmentnumber` order and gives an attachment whose MIME type is empty the one of
  its file name's extension.

## Differences found (Decision 4)

- **The size in the image fault.** `0x80072553` for an image over `MaxSizeInKB` writes both sizes in whole megabytes,
  rounded down: a 70 KB image on a 64 KB column reads "0 MB uploaded, the maximum is 0 MB." The code and status are those
  of Dataverse; the text is the server's own (Dataverse's exact text for this case is not verified here).
- **Fault texts of the Web API for a value of the wrong kind.** A string sent to an image column and an id sent to a file
  column are refused with the same code and status as through the service, but with the Web API's own conversion texts.
  Whether Dataverse's texts differ between its endpoints is not verified.
- **`attachmentcount` of a new email** is null until its first attachment is created (then 1, 2, …). Whether Dataverse
  stores 0 there is not verified; it is outside this plan's scope and pinned as it is.
- No other difference from Dataverse was found that `docs/known-issues.md` or `docs/files-and-images.md` does not already
  list.

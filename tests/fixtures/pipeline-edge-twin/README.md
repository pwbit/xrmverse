# Pipeline edge twin pins (S.2i3b2a)

What the steps of a message see as their images, what the steps, queued jobs and webhooks of a custom API and of its nested requests
see of the levels the pipeline holds, and whether a real-time workflow of scope User runs for a record, written once from the code
before these paths of the pipeline engine move, and compared on every later run. These files are **twin pins**: they hold what our own
members answer for a fixed corpus. They are not goldens of a stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `step-images.txt` | `PipelineEdgeTwinTests.Step_images_are_todays` (`tests/Xrmd.Integration.Tests/`) | for each message on `pb_pipe` (Update with a stage-20 step with a pre image of all columns, a stage-40 step with a pre image of `pb_name,pb_count` and a post image of all columns, a second stage-40 step with an image of type 2 of `pb_data`; Create with a stage-40 post image; Delete with a stage-20 pre image; Assign to another user with a stage-40 pre and post image of `ownerid,pb_name`; UpdateMultiple of two rows with an UpdateMultiple step at 20 (pre image collection of `pb_name`) and at 40 (post image collection of `pb_name,pb_count`) and an Update step at 20 merged into it (pre image of `pb_count`); CreateMultiple of two rows with a stage-40 post image collection; Update with an asynchronous stage-40 step with a pre image of all columns and a post image of `pb_name,pb_count`): the answer, the queued jobs (run by a worker of the test, then printed with their state and status) and the dump `ContextDumpPlugin` wrote at every step |
| `held-window.txt` | `PipelineEdgeTwinTests.Held_windows_are_todays` | for the unbound custom API `new_peWindowApi` (request parameters `pe_text` String required, `pe_record` Entity of `pb_pipe` optional, `Call` String optional; response property `pe_textOut` String; plug-in type `CustomApiEchoPlugin`, whose stage 30 copies each input to the output of the same name plus `Out` and, with `Call`, calls the unbound custom API `new_peInnerApi` (`Text` in, `TextOut` out, the same plug-in type) inside the level the outer request holds), with the steps: on `new_peWindowApi` a stage-20 `SetInputPlugin` (`pe_text=changed`), a stage-40 synchronous webhook (rank 1), a stage-40 synchronous `ContextDumpPlugin` (rank 2) and a stage-40 asynchronous `ContextDumpPlugin`; on `new_peInnerApi` a stage-20 synchronous webhook (rank 1), a stage-20 `ContextDumpPlugin` (rank 2), a stage-40 asynchronous `ContextDumpPlugin` and a stage-40 `CreateRecordPlugin` (config `pb_pipe`); on Create of `pb_pipe` a stage-20 `ContextDumpPlugin` (its parents are the inner and the outer level); for the requests: plain values; `pe_record` an early-bound `Xrmd.TestPlugins.EarlyBound.Pipe` (SDK entry only); `pe_record` holding an `Int32[]` (a value outside the model set); `pe_record` holding a value of a type that cannot be a data contract; the early-bound entity (SDK entry only) and the value that cannot be a data contract again without `Call`, so that the outer API's stage-40 webhook is the first step to fail: the answer (with `pe_textOut`), the queued jobs, every dump, every body the webhook receiver got and every line the executor logged |
| `record-owners.txt` | `PipelineEdgeTwinTests.Record_owners_are_todays` | for a user-owned table (`account`), an organization-owned table (`post`) and a table without an owner (`queueitem`), each with an activated real-time workflow of scope User owned by the administrator, on Create and Update (of the column the cases set) at stage 40 and Delete at stage 20, that creates a `pb_pipelog` row named after the table: Create as the administrator, with `ownerid` another user, with `owningbusinessunit` set, with `ownerid` a String; Update of a row another user owns (`account`; a plain row for the others), of a row the administrator owns, of a missing row; Delete: the answer and the number of rows the workflow created |

Each case runs through the SDK entry (`OrganizationService.ExecuteAsync(OrganizationRequest)`) and the model entry
(`OrganizationService.ExecuteAsync(Request)`, with `SdkMessages.ToModel` of a fresh copy of the same request), printed as the lines
`sdk:` and `model:`; `model: n/a` where the model entry cannot send the value (an early-bound entity). An answer is `ok` (with its
scalar results), a fault (`fault {status} 0x{code} String "…"`) or another exception (its type and message). Every value is printed
with its kind and its invariant text.

## How each test reaches the code

- Pins (a) and (c) call the administrator's organization service as `TestServices.NewOrganizationService` builds it.
- Pin (b) calls an `OrganizationService` built the same way with the host's custom API catalog, whose `PipelineExecutor` (from
  `TestServices.NewCore`) logs through a logger factory with a test logger provider: each line is printed as
  `log: <category as the provider received it> <level> <text>`, for the category `Xrmd.Pipeline.PipelineExecutor`.
- The webhook receiver is `WebhookDeliveryTests.Receiver`; the queued jobs are run by an `AsyncOperationWorker` of the test (the host's
  worker is off in the test host).
- The registration tables are cleared before and after each test (`PluginTestHelper.ClearAsync`), the classic processes deactivated
  (`WorkflowTestHelper.ClearAsync`) and the rows the tests made deleted.

## Normalisation

Ids are written by role (`{target}`, `{user}`, `{other}`, `{api}`, `{job}`, `{businessunit}`, `{queue}`, `{email}`, `{about}`; the
empty id `{empty}`), any other id as `{idN}` in first-seen order over the file; the rows the tests make have fixed ids. The identity
tokens of the dumps are numbered `@1`, `@2`… in first-seen order per case (the same `@n` is the same instance). Dates (`DateTime`
values, JSON dates and formatted dates) are `{date}`, row versions `{rowversion}`. Inside a case dumps are ordered by name, then by
content with ids and tokens blanked, then by creation order (the `Seq:` line removed); jobs by their masked text. The same files pass
on SQL Server and on PostgreSQL.

## Facts found while pinning

- For every table of the test organization (89 tables when pinned) and for an unknown name, the ownership of the SDK metadata view
  equals the model table's `OwnershipType`, with and without a session (both null for the unknown name).
- The model entry does not take Assign yet (`NotSupportedException`); that case is pinned through the SDK entry.
- A custom API's main operation runs with no configuration, so the nested Create of pin (b) is made by a step of the inner custom API,
  which runs while the outer level is held; the webhook of the inner custom API writes the held outer level as its parent, with the
  outputs stage 30 had set so far.
- An early-bound entity in `pe_record` and a value of a type that cannot be a data contract both fail the first webhook step that
  writes them (the inner custom API's) with `0x80040224`, the endpoint named, and a warning naming the exception type; an `Int32[]`
  is written by the webhook through the plug-in view, as the value itself. Through the inner call the answer's status is 400; without
  `Call` the outer API's own webhook fails first and the answer is the fault as the webhook step builds it, status 500.
- A String `ownerid` is refused by the type check of the request (`0x80040203`) on both entries. A Create of `post` or `queueitem` with
  `ownerid` is refused as an unknown column; with `owningbusinessunit` it is taken. An Update of `post` is refused by the post rules.
- The response keys a custom API does not declare are removed and logged once per request, as a warning of the executor.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

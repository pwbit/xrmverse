# Pipeline entry twin pins (S.2i3b2b2)

What the entries of the pipeline answer, what a step sees of `SetState`, of a nested call and of the inner runs, what a stage-40 step's
output edits leave in the answer, and what owns the activation of a process definition after the writes that do not move it, written
once from the code before the run of the pipeline moves onto the model, and compared on every later run. These files are **twin
pins**: they hold what our own members answer for a fixed corpus. They are not goldens of a stored or wire format, and nothing here
describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `entries.txt` | `PipelineEntryTwinTests.Entries_are_todays` (`tests/Xrmd.Integration.Tests/`) | `SetState` of a `pb_pipe` row with `Status` 2 and with `Status` -1, with a stage-20 `ContextDumpPlugin` step on Update (the stored `statecode` and `statuscode`, the audit actions of the row); `SetState` of an account, whose audit rows are written; `SetState` without `EntityMoniker` (also issued by a stage-10 `TryExecutePlugin` step on Create, which sends it without parameters) and with a `State` of another type (`Int32`); the refused activity message `Book` and the unknown message `new_peNope` (also issued by a stage-10 `TryExecutePlugin` step); a `CreateMultiple` issued by a stage-10 `TryBulkPlugin` step; an Update with a stage-40 `UpdateSelfPlugin` step (past the depth limit); a Create whose stage-20 `SharedVariablePlugin` step sets the reserved shared variable `xrmverse_MailboxDeliveryId` and then creates a row; a `CreateMultiple`, and a `SetState` without parameters, issued past the depth limit (a stage-10 `TryBulkPlugin` or `TryExecutePlugin` step and an asynchronous stage-40 `UpdateSelfPlugin` step on Update, the queued jobs run by a worker); the parent's view across a nested call (stage-20 steps on Create: `ContextDumpPlugin` sets `pb_name`, `TryExecutePlugin` calls the custom action `new_peAction`, whose stage-20 `SharedVariablePlugin` step sets a shared variable of its `ParentContext`, then a dump), and across a failing one (the same at stage 10, the custom action's stage-20 `ThrowPlugin` step failing after it); a request on the plug-in's own `InputParameters` (`ForwardInputsPlugin` at stages 20 and 40); the inner runs of an Upsert that creates, of one that updates and of a `CreateMultiple` of two rows (stage-20 `ContextDumpPlugin` steps on Create and Update); the Delete of an email with an attachment, whose attachment the core deletes as a cascade (a stage-20 `ContextDumpPlugin` step on its Delete): the answer, or the fault, then the stored rows, the jobs, the dumps and every line the executor logged |
| `outputs-and-owners.txt` | `PipelineEntryTwinTests.Stage_40_outputs_and_owner_negatives_are_todays` | the custom API `new_peEchoApi` (request parameters `Text` String, `Record` Entity of `pb_pipe` optional; response properties `TextOut` String, `RecordOut` Entity, `Count` Integer; plug-in type `CustomApiEchoPlugin`, which echoes `Text` and `Record`, leaves `Count` unset and adds the undeclared `Context`) with two stage-40 steps, `CustomApiEchoPlugin` (`output:!`: appends to `TextOut`, rewrites `Context`) and `BridgeProbePlugin` (`output|pe_extra=string:added`: adds an undeclared key); the same with `Record` an early-bound `Xrmd.TestPlugins.EarlyBound.Pipe` (SDK entry only); a Retrieve of a `pb_pipe` row with two stage-40 steps, `OutputEditorPlugin` (sets `pb_name` on `BusinessEntity`) and `BridgeProbePlugin` (adds `pe_extra`); a custom action with no step after stage 30 (an answer nobody reads); then, for a real-time on-demand process definition on `pb_pipe` owned by the administrator, through each entry: activated, an Update of `description`, an Update of `ownerid` to its current owner, then deactivated, an Update of `ownerid` to another user and a `SetState` to Activated (on the model entry, which does not take `SetState`, followed by the same activation through the SDK entry): the answer, then the owner of the definition and of its activation (`none` when it has none) |

Each case runs through the SDK entry (`OrganizationService.ExecuteAsync(OrganizationRequest)`) and the model entry
(`OrganizationService.ExecuteAsync(Request)`, with `SdkMessages.ToModel` of a fresh copy of the same request), printed as the lines
`sdk:` and `model:`; `model: n/a` where the model entry cannot send the value (an early-bound entity). A case issued by a plug-in's
nested call is printed as `nested:`: the outer Create of a `pb_pipe` row through the SDK entry, whose step issues the request and
writes what it caught into the row's `pb_data`. An answer is `ok` (`sdk:` the response's CLR type name, its `ResponseName` and its
results by key; `model:` the model answer's name, `unread: true|false` from `SdkMirror.For(request)?.IsUnread(answer)` or
`unread: n/a` when the request has no registered mirror, and its results by key; each value with its CLR type name and its invariant
text), a fault (`fault {status} 0x{code} String "…"`) or another exception (its type and message). A dump keeps, at each level of its
`ParentContext` chain, `Depth`, `InputParameters` (with what is under it), `MessageName`, `PrimaryEntityName`, `SharedVariables` (with
what is under it) and `Stage`.

## How each test reaches the code

- The cases call an `OrganizationService` built as `TestServices.NewOrganizationService` builds one, with the host's custom API
  catalog, whose `PipelineExecutor` (from `TestServices.NewCore`) logs through a logger factory with a test logger provider
  (`TwinHarness`): each line is printed as `log: <category as the provider received it> <level> <text>`, for the category
  `Xrmd.Pipeline.PipelineExecutor`. The owner writes call the administrator's organization service; the owners are read with SQL.
- Steps are registered before each entry and removed after it; the rows the case made are deleted. The organization's auditing is on
  while `entries.txt` is written.
- The registration tables are cleared before and after each test (`PluginTestHelper.ClearAsync`), the classic processes deactivated
  (`WorkflowTestHelper.ClearAsync`) and the rows and processes the tests made deleted.

## Normalisation

Ids are written by role (`{target}`, `{second}`, `{account}`, `{delivery}`, `{email}`, `{attachment}`, `{user}`, `{other}`, `{api}`,
`{definition}`; the empty id `{empty}`), any other id as `{idN}` in first-seen order over the file; the rows and processes the tests
make have fixed ids (`00000000-0000-4000-8000-00000e2e{n:D4}`), but for the email, its attachment and the rows of a Create without id.
Stored rows are ordered by their text with ids blanked. The identity tokens of the dumps are numbered `@1`, `@2`… in first-seen order
per case. Dates are `{date}` and version numbers `{rowversion}`. Inside a case dumps are ordered by name, then by their text with ids
and tokens blanked; record attributes and results are ordered by key. The same files pass on SQL Server and on PostgreSQL.

## Facts found while pinning

- The model entry of the organization service does not take `SetState`, `Book`, an unknown message or a custom action yet
  (`NotSupportedException`, "use the SDK member"); those cases are pinned as they answer.
- No answer printed here is `unread: true`: the model entry of the organization service builds its own answer for the core messages
  (`unread: n/a`) and reads the answer of a custom API (`unread: false`). The unread state of the answers of stage 30 is guarded by
  the unit tests of the chain's edge (`SdkChainEdgeTests`) and by the counts of the merge golden.
- A nested call that fails inside the transaction leaves it unusable: the outer request then fails with `500 0x80040224` ("There is no
  active transaction…") whatever the plug-in caught. The nested cases therefore issue their request from stage 10, outside the
  transaction, where the plug-in's catch reaches the stored row.
- A `CreateMultiple` or a `SetState` without parameters issued past the depth limit answers the depth-limit fault
  (`0x80044182`); the asynchronous `UpdateSelfPlugin` chain stops at depth 8 with one failed job.
- `SetState` with `Status` -1 gives the step a Target without `statuscode`; the stored `statuscode` is the state's default.
- An undeclared response key of a custom API is removed and logged once per request; a stage-40 step's change of a declared output
  is kept; an early-bound output keeps its CLR type in the SDK response. A key a stage-40 step adds to a Retrieve's outputs is not in
  its answer.
- An Update of a column other than `ownerid` on an Activated definition is refused; an Update of `ownerid` to its current owner keeps
  the activation's owner; a Draft definition whose `ownerid` was updated is activated with that owner.

## Cases left out

No test plug-in type was added for these pins, so the cases no existing plug-in can drive are left out: a `SetState` with its
parameters issued by a plug-in (`TryExecutePlugin` sends a request without parameters), a stage-40 step that sets an early-bound
output value (the early-bound value here is the one the main operation echoes), and a Retrieve whose stage-40 step sets an
early-bound value.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

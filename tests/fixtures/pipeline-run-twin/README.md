# Pipeline run twin pins (S.2i3b2b1)

What every kind of stage 30 answers, with and without a step after it, and what owns the activation of a process definition after the
writes of its owner, written once from the code before stage 30 and the response of the pipeline move, and compared on every later
run. These files are **twin pins**: they hold what our own members answer for a fixed corpus. They are not goldens of a stored or wire
format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `stage-30-answers.txt` | `PipelineRunTwinTests.Stage_30_answers_are_todays` (`tests/Xrmd.Integration.Tests/`) | for each kind of stage 30 — a Create and a Retrieve of `pb_pipe` (the core); the custom action `new_prAction` (a custom `sdkmessage` with no API); the custom API `new_prEchoApi` (request parameters `pr_text` String, `pr_record` Entity of `pb_pipe` optional, `Call` String optional; response properties `pr_textOut` String, `pr_recordOut` Entity, `pr_countOut` Integer; plug-in type `CustomApiEchoPlugin`, which sets `pr_textOut`, sets `pr_recordOut` only when `pr_record` is sent, never sets `pr_countOut`, and adds the undeclared `Context`); the same API with `pr_record` an early-bound `Xrmd.TestPlugins.EarlyBound.Pipe` (SDK entry only); the custom API `new_prWrongApi` (`Text` String optional in, `Count` Integer out; plug-in type `CustomApiWrongTypePlugin`, which sets `Count` to a String) called directly, and called by `new_prEchoApi`'s plug-in (`Call`); the XAML action `new_prXamlAction` (the provisional `action-echo` without its action call and its task: `InText` in, `OutText` out); `ExecuteWorkflow` of an on-demand real-time process on `pb_pipe`; a standard-table Upsert that creates its row and one that updates it; `CreateMultiple` of two rows; `UpsertMultiple` of two rows, the first existing — once with no step after stage 30 and once with a synchronous stage-40 `ContextDumpPlugin` step on the message (on its inner Create and Update where no step can be registered on the message itself): the answer (`sdk:` the response's CLR type name, its `ResponseName` and its results by key; `model:` the model answer's name, `unread: true|false` from `SdkMirror.For(request)?.IsUnread(answer)` or `unread: n/a` when the request has no registered mirror, and its results by key; each value with its CLR type name and its invariant text), or the fault, then the `PrimaryEntityId` and the `OutputParameters` of every stage-40 dump, and every line the executor logged |
| `definition-owners.txt` | `PipelineRunTwinTests.Definition_owner_writes_are_todays` | for a real-time on-demand process definition on `pb_pipe` owned by the administrator, activated: an Update of its `ownerid` to another user while it is Activated, an Update of its name once it is deactivated (Draft), an Assign back to the administrator once it is activated again, each through the SDK entry and the model entry: the answer, then the owner of the definition and of its activation (`none` when it has none) |

Each case runs through the SDK entry (`OrganizationService.ExecuteAsync(OrganizationRequest)`) and the model entry
(`OrganizationService.ExecuteAsync(Request)`, with `SdkMessages.ToModel` of a fresh copy of the same request), printed as the lines
`sdk:` and `model:`; `model: n/a` where the model entry cannot send the value (an early-bound entity). An answer is `ok`, a fault
(`fault {status} 0x{code} String "…"`) or another exception (its type and message).

## How each test reaches the code

- Pin (a) calls an `OrganizationService` built as `TestServices.NewOrganizationService` builds one, with the host's custom API catalog
  (so that the model entry takes a custom API), whose `PipelineExecutor` (from `TestServices.NewCore`) logs through a logger factory
  with a test logger provider: each line is printed as `log: <category as the provider received it> <level> <text>`, for the category
  `Xrmd.Pipeline.PipelineExecutor`.
- Pin (b) calls the administrator's organization service as `TestServices.NewOrganizationService` builds it; the owners are read with
  SQL.
- The registration tables are cleared before and after each test (`PluginTestHelper.ClearAsync`), the classic processes deactivated
  (`WorkflowTestHelper.ClearAsync`) and the rows and processes the tests made deleted.

## Normalisation

Ids are written by role (`{target}`, `{second}`, `{user}`, `{other}`, `{api}`, `{wrongapi}`, `{action}`, `{process}`,
`{definition}`; the empty id `{empty}`), any other id as `{idN}` in first-seen order over the file; the rows and processes the tests
make have fixed ids (`00000000-0000-4000-8000-00000e2d{n:D4}`). The identity tokens of the dumps are numbered `@1`, `@2`… in
first-seen order per case. Dates are `{date}` and version numbers `{rowversion}`. Inside a case dumps are ordered by name, then by
their text with ids and tokens blanked; record attributes and results are ordered by key. The same files pass on SQL Server and on
PostgreSQL.

## Facts found while pinning

- The model entry does not take a custom action or a XAML action yet (`NotSupportedException`), nor Assign; those cases are pinned as
  they answer.
- The model entry builds its own request and answer for Create, Retrieve, Upsert and the bulk messages, so the request it is given has
  no registered mirror there (`unread: n/a`); for a custom API and `ExecuteWorkflow` it is registered, and the answer is read
  (`unread: false`).
- No step can be registered on `ExecuteWorkflow` (it has no `sdkmessage` row), nor on Upsert or `UpsertMultiple` of a standard table
  (no `sdkmessagefilter` of those messages for it): those variants are printed as `n/a`, and the Upsert cases get steps on their inner
  Create and Update instead.
- An undeclared response key of a custom API is removed and logged once per request, as a warning of the executor; an unset declared
  output is its type's default (`Int32 0`, `null`); an early-bound output keeps its CLR type in the SDK response.
- A wrong-typed output is `500 0x80040224` when the custom API is called directly, and `400 0x80040224` with the same text when a
  plug-in's nested call made it; no stage-40 step runs in either case.
- An Update of `ownerid` on an Activated definition moves the owner of its activation with it; so does an Assign.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

# Pipeline engine twin pins (S.2i3b1)

What a plug-in sees as the primary entity of each kind of message, what the request checks of a custom API and of a XAML action
answer, and what the runs of a plug-in step answer, trace and log, written once from the code before these paths of the pipeline
engine move, and compared on every later run. These files are **twin pins**: they hold what our own members answer for a fixed
corpus. They are not goldens of a stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `primary-entities.txt` | `PipelineEngineTwinTests.Primary_entities_are_todays` (`tests/Xrmd.Integration.Tests/`) | for each message (Create of a Target with an id, without one but with `pb_pipeid` as a `Guid`, with `pb_pipeid` as a string, with neither; Update; Delete; Retrieve; RetrieveMultiple with a `QueryExpression`, a `QueryByAttribute`, a valid and a malformed `FetchExpression`; CreateMultiple with and without `EntityName`; RouteTo, RemoveFromQueue, PickFromQueue, ReleaseToQueue, AddPrincipalToQueue, RetrieveUserQueues; RetrieveEntityChanges; ExecuteCosmosSqlQuery naming its table in mixed case; SendEmail; RetrieveExchangeRate; a custom API bound to a table, bound to a collection and unbound; a XAML action bound and unbound; a custom message with no `Target`, then with a `Target` reference, a `Target` record with an id, without one (its `pb_pipeid` a `Guid`, a string, or absent) and with a `Query` of each kind, malformed and entity-less fetches included): the `PrimaryEntityName` and `PrimaryEntityId` the `ContextDumpPlugin` step at stage 10 (depth 1) dumped, or `stage 10 not reached`, and the answer. A `ThrowPlugin` step after the dump stops every message at stage 10, so no message runs its main operation. The step has no entity filter, except on Create and CreateMultiple (filtered on `pb_pipe`: the dump writes a record with Create, and a bulk step must name a table) |
| `custom-api-requests.txt` | `PipelineEngineTwinTests.Custom_api_and_action_requests_are_todays` | for the custom API `new_peTypesApi` (bound to `account`, one optional request parameter `pe_p0` … `pe_p12` per custom API type 0–12, the record types of table `account`, and the required String `pe_required`) and the XAML action `new_peTypesAction` (bound to `account`, one optional input argument of each type an action accepts, the same names, and `pe_required`): for each parameter and each sample (`bool`, `DateTime`, `decimal`, `Entity` of account and of contact, `EntityCollection` of accounts and of an account and a contact, `EntityReference` of account and of contact, `double`, `int`, `long`, `Money`, `OptionSetValue`, `OptionSetValueCollection`, `EntityReferenceCollection`, `string`, `string[]`, `Guid`), sent with the `Target` and `pe_required`, the kind of the value as each entry sends it and the outcome; then the request without the parameter, without `Target`, with a `Target` of contact, a `Target` that is a record, without `pe_required`, with two unknown parameters (`pe_zz`, then `pe_aa`) and with a `tag` |
| `plugin-step-runs.txt` | `PipelineEngineTwinTests.Plugin_step_runs_are_todays` | with the organization's plug-in trace setting at All, then at Exception, a synchronous stage-20 step on Create of `pb_pipe` for each of: `ThrowPlugin` with `sleep:0` (traces one line and succeeds), `invalid:…` (throws `InvalidPluginExecutionException`), `crash:…` (throws `InvalidOperationException`); a `plugintype` row (added with SQL) whose type the assembly lacks; `MissingDependencyPlugin` (the test plug-in assembly is deployed without the dependency it references); `ThrowPlugin` with `sleep:0` on a step with an impersonating user: the answer, every `plugintracelog` row the run wrote (type name, message name, primary entity, mode, depth, operation type, the user it was written for, the step, the trace text and the first line of the exception details; the start time and duration masked) and every line the executor logged |

Each case runs through the SDK entry (`OrganizationService.ExecuteAsync(OrganizationRequest)`) and the model entry
(`OrganizationService.ExecuteAsync(Request)`, with `SdkMessages.ToModel` of a fresh copy of the same request), printed as the lines
`sdk:` and `model:`. An answer is `ok`, a fault (`fault {status} 0x{code} String "…"`) or another exception (its type and message).
Every value is printed with its kind and its invariant text.

## How each test reaches the code

- Pins (a) and (b) call the host's `OrganizationService` of a request scope whose caller is the administrator, so that the model entry
  has the host's custom API catalog.
- Pin (c) calls an `OrganizationService` built as `TestServices.NewOrganizationService` builds one, whose `PipelineExecutor` (from
  `TestServices.NewCore`) logs into a list: the fixture does not expose the host's log lines.
- The registration tables are cleared before and after each test (`PluginTestHelper.ClearAsync`), the classic processes deactivated
  (`WorkflowTestHelper.ClearAsync`) and the rows the tests made deleted.

## Normalisation

Ids are written by role (`{target}`, `{queue}`, `{queueitem}`, `{user}`, `{email}`, `{currency}`, `{runas}`, `{step}`; the empty id
`{empty}`), any other id as `{idN}` in first-seen order; the rows the tests make have fixed ids. Trace times and durations are written
`{time}` and `{duration}`. Trace rows are ordered by type name, trace text and details (ordinal) in C#. The same files pass on SQL
Server and on PostgreSQL.

## Facts found while pinning

- The model value the SDK mirror reads in for each SDK sample of pin (b) is the one `SdkMessages.ToModel` gives (`Record`,
  `RecordCollection`, `RecordReference`, `MoneyValue`, `ChoiceValue`, `ChoiceValues`, `RecordReferenceCollection`; the primitives and
  `string[]` themselves), and `SdkTypeNames.Of` of its type is the sample's SDK type name in every case; the mirror reads a parameter
  collection into a bag in the collection's key order.
- A refusal of the model entry names the SDK type the value would have (`Money`, `OptionSetValueCollection`, …), as the SDK entry
  does; of two unknown parameters, the first in the request's order is named.
- The model entry does not take RetrieveMultiple or a custom message with plug-in steps only yet (`NotSupportedException`); those
  cases are pinned through the SDK entry.
- A Create whose `pb_pipeid` is a string is refused before stage 10; a custom message checks no parameter, so a `Target` record whose
  `pb_pipeid` is not a `Guid` reaches stage 10 with the empty id, and a malformed or entity-less fetch with the primary entity `none`.
- No test plug-in writes to the plug-in `ILogger`, so pin (c) records `log: none`; no test plug-in writes two trace lines, so the
  succeeding step is `ThrowPlugin`, which writes one.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

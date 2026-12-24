# SDK adapters pipeline twin pin (S.2i3c4)

What plug-in, webhook, asynchronous and custom API runs do in a published host on the Microsoft SDK, written once from the code
before the plug-in sandbox, the SDK chain edge, the SDK webhook sender and payload, the custom API checks and the asynchronous
context serializer move from `Xrmd.Pipeline` into `Xrmd.Sdk.Adapters`, and compared on every later run. This file is a **twin pin**:
it holds what our own code does for a fixed corpus. It is not a golden of a stored or wire format, and nothing here describes
Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `plugin-runs.txt` | `SdkAdaptersPipelineTwinTests.Plugin_runs_are_todays` (`tests/Xrmd.Integration.Tests/`) | a set-up block, then one block per case (`=== {case} ===`): the answer of the case's request (`<status> \| <code> \| <message>`, `-` for a success's code and message), the answer's body for a custom API call, the end of the system job of an asynchronous step (name, operation type, state, status, message, message name, table), the requests a webhook receiver of the test got (method, the `content-type`, `x-ms-dynamics-*` and endpoint headers, the body), the new `accounts`, `pb_pipelinetwins` and `plugintracelogs` rows read back through the Web API (each column with its kind), and every host output line the case added whose category starts with `Xrmd.Pipeline.Sandbox.`, `Xrmd.Pipeline.Tracing.`, `Xrmd.Pipeline.Webhooks.`, `Xrmd.Pipeline.PipelineExecutor` or `Xrmd.WebApi.ODataErrorMiddleware` (level, category and event id, then each message line after `  \|`) |

## The corpus

The published host of `CustomActivityHosts.WithSdkAsync` (the workflow SDK installed, so the adapters load by path; a database of
its own; the asynchronous worker on, polling every second; a plug-in timeout of 12 s). The set-up, through the Web API: a table
`pb_pipelinetwin` (`pb_name`, `pb_data`), plug-in tracing for every run (`plugintracelogsetting` 2), a text environment variable
with a value, the assembly `Xrmd.TestPlugins` and seven of its plug-in types. Each case registers its steps (and images) through the
Web API, runs one request and removes them; the plug-ins and their configurations are those their summaries document:

- `SetAttributePlugin` at stage 20 on Create of an account (`name=Named by the plug-in`);
- `CreateRecordPlugin` at stage 40 on Create of an account with `pb_pipelinetwin|system` (its organization service from
  `CreateOrganizationService(null)`, one level deeper);
- `ContextDumpPlugin` at stage 40 on Update of an account, with a pre and a post image of `name`, run by a `PATCH`;
- `EnvironmentVariablePlugin` at stage 20 on Create of a `pb_pipelinetwin`, reading the variable;
- `ThrowPlugin` with `invalid:…` and with `crash:…` at stage 20;
- `CreateRecordPlugin` as an asynchronous step (mode 1) at stage 40;
- a webhook at stage 40 on Create of an account (an HTTP header with a fixed value), delivered to an `HttpListener` of the test on
  127.0.0.1;
- a custom API bound to `CustomApiEchoPlugin` with the input `Text` and the output `TextOut`, called through the Web API, and one bound
  to `CustomApiWrongTypePlugin`, whose Integer output `Count` the plug-in sets to a text;
- last, `ThrowPlugin` with `sleep:60000` at stage 20: the plug-in timeout (the answer, the trace row and the log lines, not the
  elapsed time).

## Normalisation

Ids are `{id:n}` in order of first appearance over the file, the host's address `{host}`, times `{time}` (also the `\/Date(…)\/` of
a JSON body), database names `{database}` and the load token of a context dump (`@obj…-`) `@obj{load}-`. Each run of stack frame
lines (`at …` and `--- End of … ---`) is one `{frames}` line: a frame's source path and line change with any edit and are not
behaviour. A text of several lines is written `String (lines)`, then each line after `    | `. New rows of a table are ordered by
their text with ids and times masked. The same file passes on SQL Server and on PostgreSQL.

## Facts found while pinning

- Before this pin, the plug-in pins ran in the test process; in a published host only the tour's webhook step and the custom
  activity pin ran this code. No pin of `tests/fixtures` holds a stack frame of the code that moves.
- Every plug-in run writes one trace row (operation type 1, the step's mode and depth, the trace text and, for a failure, the
  exception's details); the webhook run writes none.
- `invalid:` answers 400 `0x80040265` with the plug-in's message; `crash:` and the timeout answer 500 `0x80040224`, and the Web API's
  error log writes them at level `fail`. The wrong output type of a custom API answers 500 `0x80040224` and is logged the same way;
  an output that a custom API does not declare is left out of the answer and logged once at level `warn`.
- The asynchronous step's job ends with state 3, status 30 and no message; the row its plug-in creates is read back after it.
- A `PATCH` of an existing account runs the Update steps one level under an Upsert: the dump's parent context is the Upsert's.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
This file is not edited once written: a pin that fails is a change of behaviour. It keeps its bytes (`-text` in `.gitattributes`).

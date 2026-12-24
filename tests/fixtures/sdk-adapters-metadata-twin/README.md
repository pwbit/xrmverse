# SDK adapters metadata twin pin (S.2i3c5)

What plug-in calls that go through the SDK records, queries and messages, the mirror's metadata converter, the SDK metadata view and
the SDK half of the `QueryExpression` reader do in a published host on the Microsoft SDK, written once from the code before those
move from `Xrmd.Abstractions`, `Xrmd.Metadata`, `Xrmd.Query` and `Xrmd.Solution` into `Xrmd.Sdk.Adapters`, and compared on every
later run. This file is a **twin pin**: it holds what our own code does for a fixed corpus. It is not a golden of a stored or wire
format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `plugin-calls.txt` | `SdkAdaptersMetadataTwinTests.Plugin_calls_are_todays` (`tests/Xrmd.Integration.Tests/`) | a set-up block, then one block per case (`=== {case} ===`): the answer of the case's request (`<status> \| <code> \| <message>`, `-` for a success's code and message), for a query each row of the answer's body (each property with its kind, properties in ordinal order of their names), the new `accounts` and `pb_metadatatwins` rows read back through the Web API (each column with its kind), and every host output line the case added whose category starts with `Xrmd.Pipeline.Sandbox.`, `Xrmd.Pipeline.PipelineExecutor` or `Xrmd.WebApi.ODataErrorMiddleware` (level, category and event id, then each message line after `  \|`) |

## The corpus

The published host of `CustomActivityHosts.WithSdkAsync` (the workflow SDK installed, so the adapters load by path; a database of
its own). The set-up, through the Web API: a table `pb_metadatatwin` (`pb_name`, `pb_data`) with one row, the assembly
`Xrmd.TestPlugins` and five of its plug-in types. Each case registers one step through the Web API, runs one request and removes the
step (before the new rows are read back); the plug-ins and their configurations are those their summaries document:

- `QueryPlugin` at stage 20 on RetrieveMultiple of `pb_metadatatwin`, with `edit|pb_name` and then with
  `replace|<fetch><entity name="pb_metadatatwin"><attribute name="pb_name"/></entity></fetch>`, each run by
  `GET pb_metadatatwins?$select=pb_name` (the Web API's query lent to the step as an SDK query and read back);
- `ContextDumpPlugin` at stage 40 on RetrieveMultiple of `pb_metadatatwin` with `pb_metadatatwin`, run by the same `GET` (the dump of
  the SDK query and of the output collection);
- `NonPipelineCallsPlugin` at stage 20 on Create of a `pb_metadatatwin`, with an empty configuration and with `system` (WhoAmI,
  RetrieveEntity and RetrieveAttribute through the plug-in's organization service: the metadata answers are built by the mirror's
  metadata converter);
- `TypedResponsesPlugin` at stage 40 on Create of an account with `pb_metadatatwin` (a Create and a `QueryExpression` RetrieveMultiple
  through the plug-in's organization service);
- `TryExecutePlugin` at stage 20 on Create of a `pb_metadatatwin` with `RetrieveEntity` (a request with no parameters: the fault as the
  plug-in catches it).

The query cases run first, while the table holds the set-up's one row only, so that every answer and every dumped collection has one
order on both engines.

## Normalisation

Ids are `{id:n}` in order of first appearance over the file, the host's address `{host}`, times `{time}` (also the `\/Date(…)\/` of
a JSON body), database names `{database}`, the load token of a context dump (`@obj…-`) `@obj{load}-` and the row version of an
`@odata.etag` `{etag}`. Each run of stack frame lines (`at <name>(…` and `--- End of … ---`) is one `{frames}` line: a frame's source
path and line change with any edit and are not behaviour. A text of several lines is written `String (lines)`, then each line after
`    | `. New rows of a table are ordered by their text with ids and times masked. The same file passes on SQL Server and on
PostgreSQL. The dump plug-in writes `{date}` and `{rowversion}` itself; a braced id in the paging cookie reads `{{id:n}}` (the braces of
the cookie around the mask).

## Facts found while pinning

- Before this pin, no published-host pin read metadata or a query through a plug-in's organization service: the plug-in pins of the
  code that moves ran in the test process, and the published-host pins of S.2i3c3 and S.2i3c4 reach it through the plug-in and
  activity contexts only. No pin of `tests/fixtures` holds a stack frame of the code that moves.
- A step that edits the Web API's query in place changes nothing: the answer holds the rows of the Web API's own query. A step that
  replaces it with a `FetchExpression` gives the fetch's rows, and those rows carry no `@odata.etag`.
- The dumped query of a Web API `GET` is a `QueryExpression` of the table with an empty column set.
- A RetrieveEntity with no parameters, caught in the plug-in, is the fault `-2147220989` with the message "Required parameter
  'LogicalName' of request 'RetrieveEntity' is missing.".
- None of the cases writes a host output line of the kept categories.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
This file is not edited once written: a pin that fails is a change of behaviour. It keeps its bytes (`-text` in `.gitattributes`).

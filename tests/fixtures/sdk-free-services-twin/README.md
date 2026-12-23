# xrmverse SDK services twin pins (S.2i3c2)

What an organization on the xrmverse SDK answers, stores and delivers through our own in-process host, written once from the
code before S.2i3c2 gives such an organization services of its own, and compared on every later run. These files are **twin
pins**: they hold what our own host answers, stores, sends and logs; nothing here describes Dataverse.

Before S.2i3c2 these answers were served, in-process, by the Microsoft SDK services the SDK adapters register (the test process
has the Microsoft SDK); after it they are served by the xrmverse SDK's own services (the model chain edge, the model webhook
sender), with the same bytes.

| File | Written by | What it holds |
| --- | --- | --- |
| `answers.txt` | `SdkFreeServicesTwinTests.Answers_of_an_organization_on_the_xrmverse_sdk_are_todays` (`tests/Xrmd.Integration.Tests/SdkFree/`) | an in-process host with `Sdk:Mode` `none` on a database of its own, through the Web API as the fixture's administrator, one line `<case> \| <status> \| <body>` per request: an account created (`Prefer: return=representation`), read, queried with OData and FetchXML, updated, upserted (creating, then updating, by `PATCH` on a fixed id); a cascading delete (an account with a contact whose `parentcustomerid` is the account and a task regarding it: both gone); `CreateMultiple`, `UpdateMultiple` and `UpsertMultiple` on `account`; a custom API without a plug-in type (one required whole number input, three response properties) called right, then with a string for the number; `ExecuteWorkflow` of an on-demand real-time workflow and the task it made; a real-time workflow on Create whose step sets the state; a change page of `contact` (`Prefer: odata.track-changes`), then its delta link after an update and a delete; `PublishDuplicateRule`, `BulkDetectDuplicates` and its job row with `data`, `RetrieveDuplicates`; an asynchronous webhook step's job row with `data` (the host's worker is off); the plug-in assembly refusal |
| `webhook.txt` | `SdkFreeServicesTwinTests.Webhook_deliveries_are_todays` | for an in-process host in mode `standard` (`## standard`), then `none` (`## none`), each on a database of its own with `Pipeline:WebhookAllowAnyPort`: a synchronous webhook step (`WebhookKey` auth) on Create of `email` delivering to a local receiver; for a delivery, a body over the size limit and a receiver answering 503 to both attempts (`### <case>`): the Web API's answer, each request received (path and query, its `x-ms-*` headers sorted, its body as received) and every log line naming the endpoint, with its level and category |

## Masks

- An id (any GUID, case ignored) is written `{id:n}`, numbered in order of first appearance in the file; the empty GUID is written
  as it is.
- A time (ISO 8601 or the JSON `/Date(…)/` form) is written `{time}`.
- A row version (an `@odata.etag` `W/"…"`, a `versionnumber`, a `$deltatoken`) is written `{version}`.
- The in-process host's base address is written `{base}/`, a local receiver's port `{port}`, the webhook key `{secret}`.
- No database name appears in these files, so `{database}` is not used.

The same files pass on SQL Server and on PostgreSQL.

## Facts checked on the code these pins were written on

- `DeleteMultiple` is refused on a standard table (`DeleteMultiple has not yet been implemented.`), so `answers.txt` has no
  `DeleteMultiple` case.
- A real-time workflow's set state step reaches the pipeline's `SetState` entry, which runs it as an Update.
- `PublishDuplicateRule` answers the job row it queues; the test runs that job with a worker of the host's services before
  `BulkDetectDuplicates`. No other job runs.
- A change page refuses `$filter`; the tracked contacts have fixed ids that sort alike on both engines.

## A missing file

`CoreDump.AssertGolden` writes a missing file once and fails the test; an existing file is never rewritten. After this item's first
task these files are not edited.

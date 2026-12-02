# Mail message golden dumps (S.2e4c2)

What `tests/Xrmd.Integration.Tests/MailMessageProbeTests.cs` saw of SendEmail, GetTrackingTokenEmail, the email send job
(`EmailSendJob`) and incoming email (`IncomingEmailImporter`, `EmailCorrelator`, `IncomingParties`), captured on the code before these
messages move from the Dataverse SDK types onto the server's model (plan S.2e4c2, Task 1; Review Focus 1 to 5). Later tasks keep these
files byte-identical. Same write-if-missing rule as the other golden directories: a missing file is written once and the test fails;
an existing file is never rewritten. `.gitattributes` disables line-ending conversion for this directory. The files hold on both
engines (SQL Server and PostgreSQL: checked on both).

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with names unique to the run (the run
id, eight characters that always hold a letter, is written `{run}`, and `{RUN}` in upper case) and fixed ids for the rows it creates,
`d0d0d0d0-0000-4000-8000-0000000c2{n:D3}`, distinct across the fixtures of the file (each test has its own hundred: sendemail 1xx,
faults 2xx, parameters 3xx, tokens 4xx, sendjob 5xx, imports 6xx, correlation 7xx, steps 8xx). A row left by an earlier run with one of
these ids is removed at the start, and each test removes in a `finally` only what it added: emails (reopened first, with their send
jobs and queue items, and the emails the test's users and teams own), contacts, accounts, queues, profiles and teams through the
service, users in SQL with their mailboxes, mail secrets, sync state, jobs, default queue, settings and roles. Each test puts back the
organization columns it changes (`trackingprefix`, `trackingtokeniddigits`, `nexttrackingnumber`, `maximumtrackingnumber`,
`allowunresolvedpartiesonemailsend`, `emailcorrelationenabled`, `blockedattachments`, `maxuploadfilesize`) and the `EmailSendFrom`
organization setting as it found them, and sets all of them explicitly before each case.

Every SendEmail case runs on its own new draft email (no Sent email or consumed token of an earlier case hides the change under
test), every import case has its own `Message-ID` (only "the same message twice" repeats one), every job case its own email, and the
job's mailbox state is set back to ready in SQL before each job case. The job's sender and the import's users get the Basic User role
(plus the privileges the case needs): without one the privilege check refuses the write before any mail rule runs.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `sendemail.txt` | `SendEmail_is_todays` | per path (`=== service ===`, `=== pipeline ===`, `=== boundary ===`, `=== webapi ===`) the 12 cases of the brief (13 on the service path: "no from" also under `CallerId` impersonation): the outcome and response (type, `ResponseName`, `Results`; status and body for the Web API), then the email's `statecode`, `statuscode`, `directioncode`, `senton` (set or null), `deliveryattempts`, `subject`, `trackingtoken`, its `from` party, the `activitypointer` state, the send job (`asyncoperation`: operation type, name, message name, `data`, owner and regarding, not its state), the queue items' state and the organization's `nexttrackingnumber` |
| `faults.txt` | `Mail_message_faults_are_todays` | one line per path and case, `{path} {case}: {type}\|0x{code}\|{status}\|{message}` or `OK {response}\|{name}`: the SendEmail and GetTrackingTokenEmail refusals of the brief; the server values case on the boundary only |
| `parameters.txt` | `Mail_message_parameters_reach_the_core_as_today` | Review Focus 1, through the service, the pipeline and the boundary: per message and value the outcome line, the request name and each parameter's CLR type the `CoreOperations.MessageRequest` seam saw (`seam: Name(key: Type, …)`, or `not reached`), `CoreDump.RequestText` of the caller's request after the call, and the email's state and token |
| `tokens.txt` | `Tracking_tokens_are_todays` | GetTrackingTokenEmail per path and the Web API with tracking on: two calls in a row (with and without `Subject`, from 7), at the maximum (next 9, maximum 9) and past it, then a call at the boundary rolled back; the response line and `nexttrackingnumber` after each |
| `sendjob.txt` | `Send_jobs_are_todays` | `EmailSendJob.RunAsync` with a recording provider (as `EmailSendTests`), per case: the run's message, its suspension (delay and `data`), the provider calls (from, to, subject, `In-Reply-To`, `References`), the email's state, status, `deliveryattempts`, `messageid`, `inreplyto`, `senton`, the sender mailbox's `outgoingemailstatus`, `lastsyncerror`, `lastsyncerrorcount`, the queue items' state and the outgoing message key |
| `imports.txt` | `Imports_are_todays` | the `MaxLength` of `subject`, `description` and `messageid`, then per case `IncomingEmailImporter.ImportAsync` (as `IncomingKit.ImportAsync`): the outcome, the email found by its message key (state, direction, the lengths of `subject` and `description`, `messageid`, `inreplyto`, `conversationindex`, `sender`, `torecipients`, `isduplicatesenderunresolved`, `correlationmethod`, the source of `senton`, owner, regarding, parent and `emailsender` named), its party rows, attachments, notes and queue items |
| `correlation.txt` | `Correlation_and_parties_are_todays` | `EmailCorrelator.CorrelateAsync` for eight cases (`method`, parent, regarding as `{table}:{named}`, or the exception type and text); `IncomingParties.ResolveAsync` for eight addresses (each address, its key and its records); `IncomingParties.Build` for three messages (the sender, the ambiguity flag and each party as `{list} mask= partyid= addressused=`, without the order of its attributes). Written as values, never CLR types, because those types change by design in Task 2 |
| `steps.txt` | `Mail_message_steps_are_todays` | the catalog rows and `IsEventOn` of seven (message, table) pairs; the registration of a synchronous pre-operation (20) and post-operation (40) step (the context dump plug-in of `PluginContextGoldenTests`) on each, the post-operation one on the Create of `email` with a post image (`correlationmethod`, `senton`, `emailsender`); a synchronous pre-operation (20) webhook step (a service endpoint on a local receiver, as `WebhookDeliveryTests`) on the Create of `email` and on AddToQueue; then the dumps (`PrimaryEntityName`, `InputParameters` by name with CLR types, `SharedVariables`, `PostEntityImages`) and the webhook deliveries (request name, `MessageName`, `PrimaryEntityName`, `Stage`, `Depth`) of SendEmail, of GetTrackingTokenEmail, and of an import into a queue mailbox from a contact the queue's owner owns and reads (so `emailsender` is set), with `fine.txt` and `run.exe` |

## Paths (Step 1 checked)

- **service**: `OrganizationService.ExecuteAsync` as the administrator (or, for the impersonation case, with `CallerId` set to a user
  with the Basic User role).
- **pipeline**: `CoreScenarios.ViaPipelineAsync` (`CoreResponseGoldenTests.cs`): `PipelineExecutor.ExecuteAsync` at depth 1 with no
  session.
- **boundary** (the plug-in path): `IPipelineCore.ExecuteCoreAsync` (as `PipelineCoreSdk` calls it) as the administrator, with the
  pipeline's nested delegate, in a transaction of its own **committed** when the call succeeds and rolled back when it fails; the
  "rolled back" case of `tokens.txt` rolls back a call that succeeded.
- **webapi**: `/api/data/v9.2/` on the shared host (`kit.CreateClient()`, a token of the administrator): the bound action
  `POST emails({id})/Microsoft.Dynamics.CRM.SendEmail` and the unbound action `POST GetTrackingTokenEmail` with `{"Subject": …}`.
  **The Web API answers both messages** (`ActionController` declares GetTrackingTokenEmail), so `sendemail.txt` and `tokens.txt` have
  `webapi` lines. The other files leave the Web API out: `faults.txt` and `parameters.txt` probe CLR types the JSON body cannot carry
  (a `Guid` against a string, an `EntityReference`), and the `MessageRequest` seam's `AsyncLocal` does not flow through the test server
  (as found in S.2e4c1); the impersonation case is the service's `CallerId`.

`sendjob.txt`, `imports.txt` and `correlation.txt` call the public classes directly (`EmailSendJob`, `IncomingEmailImporter`,
`EmailCorrelator`, `IncomingParties`) on sessions of their own; `steps.txt` uses the service for SendEmail and GetTrackingTokenEmail
and the importer for the import.

**Step 1.**

- **What reaches the core** (`parameters.txt`), on the service, pipeline and boundary paths alike: SendEmail's `EmailId` as
  `System.Guid` (a string as `System.String`; an `EntityReference` as the model's `Xrmd.Model.Records.RecordReference`), `IssueSend`
  as `System.Boolean` (a string as `System.String`), `TrackingToken` as `System.String` (an `int` as `System.Int32`);
  GetTrackingTokenEmail's `Subject` as `System.String` (an `int` as `System.Int32`, an `EntityReference` as `RecordReference`). The
  request name reaches the seam as the caller wrote it (`sendemail`). **No SDK type reaches the core.**
- **Catalog** (`steps.txt`): SendEmail has an `sdkmessage` row and a filter on `email`, and `IsEventOn` is true; the import's Create of
  `email`, `activitymimeattachment`, `annotation` and `queueitem` have their rows and filters, `IsEventOn` true. **GetTrackingTokenEmail
  has no `sdkmessage` row**, so its step registration is refused ("sdkmessage With Id = … Does Not Exist", 404) and its call runs no
  step (`dumps: 0`). **AddToQueue** has an `sdkmessage` row and no filter: its steps register with no table and run.
- **Each case makes a real change**: every SendEmail case has its own draft, every import its own `Message-ID`, every job case its own
  email and a mailbox set back to ready.

## Normalisation

`CoreScenarioKit.Normalize` over the whole file: the ids the test names (`{a:email 3 service}`, `{a:queue}`, `{a:sender mailbox}`,
`{a:imported email}`...) and the kit's known ids (`{user}` the administrator, `{businessunit}`, `{organization}`) by role, every other id
`{id1}`, `{id2}`... in first-seen order, an id no row has `{unknown}`, formatted dates `{date}`; the generated Message-IDs
(`<32 hex@domain>`) `{messageid}@`; then the run id `{run}` and `{RUN}`. Stored rows are written `column=value` without the engine's
CLR type (dates `{date}`, Booleans `0`/`1`), in the order of their masked text, so they read the same on both engines. The Web API
bodies are re-written with their properties in name order and ISO dates `{date}`. A suspension's delay is written from the run's start
(`+00:01:00`). In `imports.txt`, `senton` is written as its source (`the Date header` or `the received time`), and an address or a
text longer than 100 characters in `correlation.txt` by its length. In `steps.txt` the plug-in's object tokens are numbered `@1`,
`@2`... in first-seen order.

## What today's code shows (recorded as it is)

- **No path difference.** In `sendemail.txt`, `faults.txt`, `parameters.txt` and `tokens.txt` the service, pipeline, boundary and Web
  API lines are the same once the path name is taken out, apart from the cases only one path runs (impersonation on the service,
  server values and the rollback on the boundary).
- **SendEmail with `IssueSend` false** marks the email Sent (1, 3) with `senton` set and queues no job; with `IssueSend` true it is
  Pending Send (1, 6), `deliveryattempts` 0, and a send job (`operationtype` 99011, `data` `{"emailId": …}`, plus `queueItems` when the
  sender is a queue with an active item, which it deactivates) is queued for the caller (the impersonated user under `CallerId`).
- **Tracking tokens on SendEmail**: a given `TrackingToken` is stored and appended to the subject when the subject does not hold it,
  without taking a number; tracking on with none takes the next number and appends it; a failed email sent again keeps the token its
  subject holds (no number taken); another email's token in the subject does not count (a new one is appended); with tracking off a
  given token is stored but not appended; no subject becomes the token alone. An empty `TrackingToken` stores null, spaces are stored as
  sent, an `int` is ignored.
- **Refusals**: `EmailId` other than a `Guid` (a string, an `EntityReference`) is "missing or not a Guid"; `IssueSend` other than a
  Boolean likewise; a sender other than the caller or a queue, an unresolved recipient (setting off), `queueOnly` with a user or no
  sender, an unknown policy value, a subject the token pushes past `MaxLength` 800, each with its own message; server values on
  SendEmail at the boundary are an `InvalidOperationException`. GetTrackingTokenEmail refuses a non-string `Subject`, tracking off and
  a counter past `maximumtrackingnumber`.
- **GetTrackingTokenEmail** takes the next number on every path; a call rolled back at the boundary leaves the counter as it was.
- **The send job** re-checks at run time the sender (a queue no longer readable, a user who is not the owner), the policy and each
  mailbox reason before calling the provider, and fails the email (0, 8) with the reason as the run's message. A recipient without an
  address or with an invalid one fails it the same way. A permanent failure fails the email after one attempt, keeps its Message-ID and
  key, and sets the mailbox's `outgoingemailstatus` 2 and `lastsyncerror`; a transient one leaves the email Pending Send and suspends
  the run one minute with `{"emailId": …, "attempts": 1}`; a recipient-scoped permanent failure (550) of a queue sender leaves the
  mailbox as it was and reactivates the queue items SendEmail deactivated. A reply in a chain sends `In-Reply-To` and `References`
  from the parent chain.
- **Imports**: a queue mailbox's email is owned by the queue's owner (a team for a team-owned queue) with an active queue item; a user
  mailbox's by the user. A reply whose parent's regarding record the delivery user cannot append to keeps the parent and drops the
  regarding; when it cannot append to either, neither is set and `correlationmethod` is 0. A sender the user cannot read, or matching
  two contacts, is left unresolved (the second sets `isduplicatesenderunresolved`). A recipient matching a contact and an account gets
  a party for each. An address repeated (in another case) gets one party while `torecipients` keeps every one. No From stores an empty
  `sender` and no from party; no Date takes the received time. The `subject` is cut to 800; a `Message-ID` longer than 320 is not
  stored (`messageid` null); `description` has a `MaxLength` of 1073741823, so the long body (20000 characters) is stored whole. A
  blocked and an oversized attachment are left out and listed in a note "Attachments not imported". The same message twice is
  `Duplicate`; a message the mailbox's filter refuses is `Filtered` and creates no email.
- **Correlation**: `In-Reply-To` and `References` (the last known one) give method 3, a tracking token 4, a conversation index 5, each
  with the parent's regarding; correlation off and no hit give 0; a parent without regarding gives the parent and no regarding; a
  regarding of an unknown object type code throws `UnresolvedRegardingException`.
- **Parties**: `ResolveAsync` keys addresses trimmed and in lower case (one key for an address and its upper-case form with spaces)
  and also answers an address longer than `addressused` allows (with no record); `Build` leaves an ambiguous sender unresolved and
  drops a repeated address.
- **Steps**: SendEmail's steps see `EmailId` (`Guid`) and `IssueSend` (`Boolean`) on `email`; the import's steps (depth 1, and the
  nested `queueitem` Create at depth 2) see the delivery shared variable `xrmverse_MailboxDeliveryId`; the email Create's post image
  holds `correlationmethod`, `senton` and `emailsender` (the resolved sender contact). The import's webhook steps each receive one
  delivery: `Create` on `email` and `AddToQueue` on `email`, stage 20, depth 1; SendEmail and GetTrackingTokenEmail send none.

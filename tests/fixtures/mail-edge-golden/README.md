# Mail row rules edge golden dumps (S.2e4c1)

What `tests/Xrmd.Integration.Tests/MailEdgeProbeTests.cs` saw of the mail row rules (the email server profile rules, the mailbox rules
of users, queues and mailboxes, the organization's `trackingtokenidbase`), the attachment rules, the mail connections and the mailbox
test jobs, captured on the code before these rules move from the Dataverse SDK types onto the server's model (plan S.2e4c1, Task 1;
Review Focus 1 to 5). Later tasks keep these files byte-identical. Same write-if-missing rule as the other golden directories: a
missing file is written once and the test fails; an existing file is never rewritten. `.gitattributes` disables line-ending
conversion for this directory. The files hold on both engines (SQL Server and PostgreSQL: checked on both).

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with names unique to the run (the run
id is written `{run}`, and `{RUN}` in upper case) and fixed ids for the rows it creates,
`d0d0d0d0-0000-4000-8000-0000000c1{n:D3}`, distinct across the fixtures of the file (each test has its own hundred: rows 1xx, faults
2xx, values 3xx, attachments 4xx, connections 5xx, jobs 6xx, steps 7xx). A row left by an earlier run with one of these ids is removed
at the start, and each test removes in a `finally` only what it added: queues, profiles, contacts, mailboxes, emails and teams through
the service (an email is reopened first; a profile is unset from the mailboxes that name it first), users in SQL (a user cannot be
deleted through the service) with their mailboxes, mail secrets, sync state, jobs, default queue, settings and roles.
`Mail_faults_are_todays` puts the organization's `trackingtokenidbase` back as it found it.

In `rows.txt` a queue's new owner (a second user) and the team it is assigned to get the Basic User role: without one the assignee's
privilege check refuses the write (403) before any mail rule runs.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `rows.txt` | `Mail_rows_are_todays` | per path (`=== service ===`, `=== pipeline ===`, `=== boundary ===`, each with its own fixtures) the steps of the brief, each with its fault line and, when it passed, the stored rows it leaves: the profile's protocol, retrieval and authority columns (Review Focus 3); the owner's address, approval and delivery columns, then all mailbox columns but the timestamps (by name), the `meta.mailbox_sync` rows (`generation`, `failcount`) and the names of the `meta.mail_secret` rows (Review Focus 4); the mailbox's server columns sent back as stored and changed, `regardingobjectid` sent back and changed, the incoming columns without and with `incomingemailstatus` (Review Focus 2) |
| `faults.txt` | `Mail_faults_are_todays` | one line per path and case, `{path} {case}: {type}\|0x{code}\|{status}\|{message}` or `OK {response}\|{name}`: the profile refusals, Outlook (1) and Forward Mailbox (3) on both delivery columns of `mailbox`, `queue` and `systemuser`, `trackingtokenidbase` 7, 0 and null, each mailbox server column changed by a caller, `regardingobjectid` changed |
| `values.txt` | `Mail_values_reach_the_rules_as_today` | Review Focus 1, on a queue and a user, through the service and the boundary: a delivery method as an `OptionSetValue`, as an `int` in the Target, the approval as an `int`, an early-bound Target (`[EntityLogicalName]` subclasses of `Entity`); each with the outcome line, the request after the call (`CoreDump.RequestText`) and the owner's stored columns; then an `int` a synchronous pre-operation plug-in (`SetTypedAttributePlugin`) sets, through the service; then the Web API with JSON numbers on `queues`, `systemusers` and `mailboxes` (status, body, stored columns) |
| `attachments.txt` | `Attachment_rules_are_todays` | Review Focus 5: through the service, the Web API and an email being imported, per case the fault line or the attachment's `attachmentnumber`, `objectid` and the email's `attachmentcount` |
| `connections.txt` | `Mail_connections_are_todays` | the row an Update to Auto Detect (both sides) leaves on a stored SMTP profile; then `MailConnections.ResolveAsync` (outgoing) and `ResolveIncomingAsync` (incoming) for six profiles and a user's mailbox (with a user name and a password): the kind, the profile's fields, the credential user name and whether each secret is present (never its value: the test checks that no secret value reaches the file); then the setup texts of a missing, an inactive and a refused (server type 1 stored in SQL) profile |
| `jobs.txt` | `Mailbox_test_jobs_are_todays` | the `TestMailbox` `asyncoperation` rows after a mailbox Update with `testemailconfigurationscheduled` true by the server (`Caller.Internal`, boundary), by its user, by the administrator while one waits, and a Create by the administrator (scheduled and not); then `MailboxTestJob.RunAsync` with a recording provider on a mailbox without owner, a mailbox that is not its owner's default and a ready one: the run's message, the provider calls and the mailbox's test columns |
| `steps.txt` | `Mail_steps_are_todays` | the registration of a synchronous pre-operation (20) and post-operation (40) step (the context dump plug-in of `PluginContextGoldenTests`) on the Update of `mailbox` and `queue`, then for an address change and a delivery method change on each the `InputParameters` each step saw |

## Paths (Step 1 checked)

- **service**: `OrganizationService.ExecuteAsync` as the administrator.
- **pipeline**: `CoreScenarios.ViaPipelineAsync` (`CoreResponseGoldenTests.cs`): `PipelineExecutor.ExecuteAsync` at depth 1 with no session.
- **boundary** (the plug-in path): `IPipelineCore.ExecuteCoreAsync` (as `PipelineCoreSdk` calls it) as the administrator (or the
  caller a case names), with the pipeline's nested delegate, in a transaction of its own **committed** when the call succeeds and
  rolled back when it fails (as `CoreScenarios.ViaCoreAsync`): the rows a write leaves are read after it. The `import` path of
  `attachments.txt` is this path inside `EmailAttachments.BeginImport` on its session.
- **webapi**: `/api/data/v9.2/` on the shared host (`kit.CreateClient()`, a `DevTokenFactory` token of the administrator), in
  `values.txt` and `attachments.txt` only.

`values.txt` uses the service and boundary paths (and the Web API), as the brief asks; `attachments.txt` the service, the Web API and
the import path; `jobs.txt` the path each case names; `steps.txt` the service.

**Step 1.** `SdkMessageCatalog.IsEventOn` is true for Create, Update, CreateMultiple and UpdateMultiple on `emailserverprofile`,
`mailbox`, `queue`, `systemuser`, `organization` and `activitymimeattachment`, and the steps of `steps.txt` register. Observed through
the `CoreOperations.MessageRequest` seam on the service, pipeline and boundary paths, every Create and Update Target of these tables
reaches the core as `Xrmd.Model.Records.Record`, its choices as `ChoiceValue`, lookups as `RecordReference`, strings as `String`,
`trackingtokenidbase` (an integer column) as `Int32`: **no SDK type reaches the core.** An `int` in a choice column (in the Target, or
set by a pre-operation plug-in) reaches the core as `Int32` on the pipeline and boundary paths (the service refuses it before) and the
entity validator refuses it ("expects a value of type OptionSetValue, got Int32") before any mail rule runs. The seam's `AsyncLocal`
does not flow through the test server, so the Web API cannot be observed this way; its outcomes (JSON numbers arrive typed) match the
SDK ones.

## Normalisation

`CoreScenarioKit.Normalize` over the whole file: the ids the test names (`{a:user service}`, `{a:mailbox service}`,
`{a:queue mailbox service}`, `{a:profile3 service}`, `{a:attachment webapi first}`...) and the kit's known ids (`{user}`,
`{businessunit}`...) by role, every other id `{id1}`, `{id2}`... in first-seen order (none is left in these files), formatted dates
`{date}`; then the run id `{run}` and `{RUN}`. Stored rows are written `column=value` without the engine's CLR type (dates `{date}`,
Booleans `0`/`1`), in the order of their masked text, so they read the same on both engines. The Web API bodies are re-written with
their properties in name order, ISO dates `{date}`, etags `{etag}` and `versionnumber` `{rowversion}`. In `steps.txt` the plug-in's
object tokens are numbered `@1`, `@2`... in first-seen order.

## What today's code shows (recorded as it is)

- **No path difference.** In `rows.txt` and `faults.txt` the service, pipeline and boundary paths give the same lines once the path
  name is taken out; in `values.txt` the service and boundary lines are the same.
- **Auto Detect on an Update of a stored SMTP profile is stored as 0.** A Create with Auto Detect (0) stores Basic (3). An Update that
  sends 0 on a profile whose stored protocol is already Basic leaves 0 stored (the settled Basic equals the stored value, so it is not
  written back); the same for `incomingauthenticationprotocol` (`connections.txt`, first row: both sides stored 0). The connections
  read such a profile as Protocol 3 on both sides.
- **An Update of a stored profile's name alone runs no rule**: a stored protocol the rules refuse (NTLM, set in SQL) stays.
- **The option metadata refuses some values before the mail rule**: Outlook (1) on `queue`'s delivery columns and Forward Mailbox (3)
  on `outgoingemaildeliverymethod` of `queue`, `mailbox` and `systemuser` answer "Value N is not a valid option…"; the mail rule's own
  message ("Outlook (1) is not a supported value…") is seen on the other columns. `values.txt` runs its cases on a user as well for
  this reason.
- **An `int` in a choice column is refused** by the entity validator on every path (Target or pre-operation plug-in); JSON numbers
  through the Web API are accepted as choices.
- **Addresses.** An address differing only in case or in surrounding spaces keeps the approval (the spaces are stored as sent); an
  address of spaces only and a null address set the approval to Empty (0); a new address sets it to Pending (2), also when the stored
  approval is sent with it; a new address sent with another approval (administrator) keeps that approval.
- **An owner's delivery method change reaches its mailbox.** Before "outgoing delivery method changed" the mailbox's own method is set
  back to 0 in SQL; the owner's change 0 → 2 writes 2 on the mailbox and leaves `outgoingemailstatus` and the sync state as they were
  (only an address change resets the statuses). The incoming method change writes the mailbox's method, resets `incomingemailstatus`
  to 0 and starts a sync generation.
- **A mailbox's incoming columns** (profile, user name, password, incoming method, `enabledforincomingemail`) changed without
  `incomingemailstatus` reset the status to 0 and start a sync generation; sent with `incomingemailstatus` as stored they do not. A
  value sent back as stored resets nothing.
- **A mailbox's server columns** sent back as stored pass; changed by a caller they are refused, as is a changed `regardingobjectid`.
- **A queue's owner change** (Update of `ownerid`, Assign to a team) moves its mailbox's owner with it and resets nothing.
- **Attachments**: a `contact` or an `EntityReference` without `LogicalName` in `objectid` is refused by the lookup target check
  before the attachment rule (service); the Web API refuses the contact bind in its own words. An email being imported takes
  attachments while received; another email than the one being imported does not.
- **Not expressible**, recorded as such in the file: an attachment on an email being imported through the service or the Web API (no
  session to import on; see the import path), an `EntityReference` without `LogicalName` through the Web API (an `@odata.bind` names
  its entity set).
- **Mailbox test jobs**: an Update by the server (`Caller.Internal`) queues no job; an Update by the user queues one owned by the user;
  a second Update while it waits queues none; an administrator's Create of a second mailbox queues one owned by the administrator.

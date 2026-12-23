# SDK adapters move twin pin (S.2i3c3)

What custom workflow activity runs do in a published host on the Microsoft SDK, written once from the code before the custom
activity runner, its organization service factory and its context proxy move from `Xrmd.Workflows` into `Xrmd.Sdk.Adapters`, and
compared on every later run. This file is a **twin pin**: it holds what our own code does for a fixed corpus. It is not a golden of a
stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `custom-activity.txt` | `SdkAdaptersMoveTwinTests.Custom_activity_runs_are_todays` (`tests/Xrmd.Integration.Tests/`) | one block per case (`=== {case} ===`), each the create of an account (with an id given by the test) that an activated definition with a custom activity step runs on: the account's id, the answer (`<status> \| <code> \| <message>`, `-` for a success's code and message), the status of a read of the account afterwards, the new `tasks`, `annotations` and `plugintracelogs` rows read back through the Web API (each column with its kind), the job's end (state, status, message) for a background run, and every host output line the case added whose category starts with `Xrmd.Workflows.Custom.` or `Xrmd.Pipeline.Tracing.` (level, category and event id, then each message line after `  \|`); then the answer of a dry run of `POST /authoring/workflows/apply` |

## The corpus

The activities of `Xrmd.TestWorkflowActivities`, registered as `CustomWorkflowActivityTests` registers them, on the published host
of `CustomActivityHosts.WithSdkAsync` (the workflow SDK installed, a database of its own):

- `CreateTaskActivity` in real time (stage 40), as a user the test adds: a task from a text and a reference input, its output read by
  the next step, which creates a note on the task;
- `DescribeContextActivity` in real time as that user, and in the background (started by that user, run as the job owner);
- a missing required input; `ThrowActivity` abort in real time and in the background; a crash in real time; a failure of the
  activity's service, swallowed; `Stop` with the status succeeded and with the status canceled; an activity type that is not
  registered;
- a dry run of `POST /authoring/workflows/apply` of a definition whose step calls `EchoTypesActivity` with its input `Label` and an
  unknown input: the error lists the inputs the authoring reads of the activity.

## Normalisation

Ids are `{id:n}` in order of first appearance over the file; times would be `{time}` and database names `{database}` (none appear
today). Each run of stack frame lines (`at …` and `--- End of … ---`) is one `{frames}` line: a frame's source path and line change
with any edit and are not behaviour. A text of several lines is written `String (lines)`, then each line after `    | `. New rows of a
table are ordered by their text with ids and times masked. The same file passes on SQL Server and on PostgreSQL.

## Facts found while pinning

- The custom activity runner logs one line, at level `fail`, for an unexpected failure (the crash): the activity's type, the
  workflow, the step, the exception and the trace text. An abort, a stop, a swallowed failure, a missing input and an unregistered
  type log no line of these categories.
- The abort (in real time and in the background) and the crash write a trace row of operation type 2 with the exception's details;
  the swallowed failure, which ends with the 500 of a transaction that can no longer commit, writes none.
- The answers of a failed real-time run roll the create back: the account reads back 404.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

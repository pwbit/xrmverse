# SDK halves twin pins (S.2i3a)

What the workflow authoring environment reads of the registered custom workflow activities, and what the doctor's plug-in assembly
checks answer, written once from the code before these paths reach the plug-in assembly loader through interfaces, and compared on
every later run. These files are **twin pins**: they hold what our own members answer for a fixed corpus. They are not goldens of a
stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `activity-arguments.txt` | `SdkHalvesTwinTests.Activity_arguments_are_todays` (`tests/Xrmd.Integration.Tests/`) | for each probe (an activity type and the assembly name a workflow step gives: each type of `Xrmd.TestWorkflowActivities`, a type it lacks, a type nobody registered, the assembly's full name and an unknown assembly name): (1) in the in-process host, where the workflow SDK is not installed, with the test activity assembly and two of its activities registered through the organization service and a flagged type the assembly lacks added with SQL: `WorkflowSdkAvailable`, then `IsWorkflowActivity` and `WorkflowActivityArguments` (each argument's direction, name and CLR type text, or `null`) of the environment of `WorkflowAuthoring`; (2) in a published host with the workflow SDK, on a database of its own, with the test activity assembly imported with five activity types, flagged types the loader refuses (`ActivityBase`, abstract; `NotAnActivity`, no activity), an inherited activity (`DerivedActivity`), a flagged type the assembly lacks, and a second assembly row under the same name whose content is the test plug-in assembly, its id sorting first, naming `DescribeContextActivity`: the status and errors of `POST /authoring/workflows/apply?dryRun=true` for a workflow with one custom activity step with an unknown input and output (the compiler lists the inputs and outputs it read), then, when inputs are listed, with each input given the text `shx` (the input's type decides the error) |
| `doctor-assemblies.txt` | `SdkHalvesTwinTests.Doctor_assembly_checks_are_todays` (`tests/Xrmd.Integration.Tests/`) | `GET /admin/doctor` in the in-process host with the early-bound test plug-in assembly, the test plug-in assembly (deployed without the dependency it references) and the test activity assembly registered through the organization service, and, with SQL, a row whose content is not a .NET assembly and two rows sharing a name: every `pluginAssemblies` and `pluginAssembly:*` check (name, status, detail) |

Every value is printed with its kind (`String`, `Boolean`) and its invariant text; an HTTP answer as its status code.

## How each test reaches the code

- Pin (a) part 1 reads the environment through `WorkflowAuthoring.EnvironmentAsync` and `IAuthoringEnvironment`; part 2 goes through
  the authoring endpoint of a published host started by `CustomActivityHosts.WithSdkAsync` (the host of the custom activity tests).
- Pin (b) goes through `GET /admin/doctor` of the in-process host.
- The registration tables of the in-process host are cleared before and after each test (`PluginTestHelper.ClearAsync`).

## Normalisation

The ids of the assembly rows the doctor names are written by role (`{shShared:1}`, `{shShared:2}`, …); the rows the tests add with SQL
have fixed ids that sort in the same order on SQL Server and on PostgreSQL. The doctor's checks are ordered by name, status and detail
(ordinal) in C#. The process names and the probe order are fixed, so the error positions are the same on every run. The same files
pass on SQL Server and on PostgreSQL.

## Facts found while pinning

- Without the workflow SDK, the authoring environment knows which activities are registered (by type and the assembly's simple name;
  a full assembly name matches) and reads no arguments: every probe is `null`.
- With the workflow SDK, the arguments are listed by property name in ordinal order, an inherited output included; a type the loader
  refuses (abstract, not an activity, missing from the assembly) has no arguments, and the compiler then cannot type a literal input.
- Of two assembly rows sharing a name, the activities of the row whose id sorts first are read: here the second row, whose content
  holds no activity, so `DescribeContextActivity` has no arguments.
- The doctor names each reference an assembly cannot resolve, reports a content that is not a .NET assembly as one that cannot be
  loaded, and adds one `pluginAssemblies` warning for rows sharing a name, beside a check of each row.
- The `pluginAssembly:shActivities` line of `doctor-assemblies.txt` is an `error` naming `Microsoft.Xrm.Sdk.Workflow` because the
  in-process test host does not have the workflow SDK (only published hosts install it), so the activity assembly's reference to it
  cannot be resolved there.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

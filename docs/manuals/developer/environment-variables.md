# Environment variables

[← Developer manual](README.md)

## Introduction

An **environment variable** is a named setting that a solution ships, such as a service URL or an approver's email, whose
value changes from one environment to the next. The solution carries the **definition** (name, type, default value) and,
optionally, a **value**; an administrator sets the value of each environment after the import, and plug-ins, flows and form
scripts read it at run time. The Microsoft documentation describes the feature in
[Environment variables overview](https://learn.microsoft.com/power-apps/maker/data-platform/environmentvariables) and the
table references of
[environmentvariabledefinition](https://learn.microsoft.com/power-apps/developer/data-platform/reference/entities/environmentvariabledefinition)
and
[environmentvariablevalue](https://learn.microsoft.com/power-apps/developer/data-platform/reference/entities/environmentvariablevalue).
xrmverse keeps the same tables, solution files and plug-in interface, so a solution that uses environment variables imports
and its code reads them unchanged. This page says what xrmverse does and where it stops.

### Compared with Dataverse

| Area | xrmverse | Compared with Dataverse |
|---|---|---|
| Tables and solution files | `environmentvariabledefinition`, `environmentvariablevalue`, the same folders in a solution | Same |
| Plug-in interface | `IEnvironmentVariableService.RetrieveEnvironmentVariableValue` | Same |
| Secret variables | Stored encrypted in xrmverse (`secretstore` 1); read with `RetrieveEnvironmentVariableSecretValue`. Azure Key Vault (`secretstore` 0) refused | **Narrower**: no Key Vault; plug-ins cannot read secrets. In xrmverse a secret value is never written to or read from a solution |
| Data source variables | Stored as text, nothing resolves them | **Narrower**: no connection references |
| Type validation | None: values are stored as text | **Narrower** |
| Values in solutions | Travel with their definition, except a Secret with `secretstore` 1 (see [Secrets in solutions](#secrets-in-solutions)); not a component of their own | **Differs**: a value is component 381 in Dataverse |
| Web admin | No page: use `xrmd envvar`, the Web API or the SDK | Not applicable |

### Tasks at a glance

| Task | How | Chapter |
|---|---|---|
| Ship a variable | In a solution | [Solutions](#solutions) |
| Set the value of an environment | `xrmd envvar set` | [The CLI](#the-cli) |
| Read it in a plug-in | `IEnvironmentVariableService` | [Plug-ins](#plug-ins) |
| Read it from any client | Query the two tables | [The tables](#the-tables) |
| Keep a token or password | A Secret variable | [Secret variables](#secret-variables) |
| Read a secret | `RetrieveEnvironmentVariableSecretValue` | [Reading a secret](#reading-a-secret) |

## The tables

Every organization has two user-owned tables with the Dataverse names (details in [System tables](system-tables.md)):

| Table | Entity set | Type code | Columns |
|---|---|---|---|
| `environmentvariabledefinition` | `environmentvariabledefinitions` | 380 | `schemaname` (required), `displayname`, `description`, `defaultvalue`, `type`, `isrequired`, `secretstore`, `valueschema`, `introducedversion`, `hint` |
| `environmentvariablevalue` | `environmentvariablevalues` | 381 | `schemaname`, `value` and the required lookup `environmentvariabledefinitionid` |

`type` is a choice: 100000000 String (the default), 100000001 Number, 100000002 Boolean, 100000003 JSON, 100000004 Data source,
100000005 Secret. The relationship `environmentvariabledefinition_environmentvariablevalue` cascades Delete, Assign and
Reparent: deleting a definition deletes its value.

They are ordinary tables for every read path: the SDK, the Web API, FetchXML and QueryExpression, including the usual
helper code that queries the definition with an outer link to its value. The Basic User role reads both at Global depth, so
plug-ins and form scripts read them as the calling user; System Administrator and System Customizer hold every privilege on
them.

## Writing rows

Clients create, update and delete both tables, as on Dataverse. The server refuses with a 400 that names the problem:

- a definition whose `schemaname` equals another one's without regard to case, or a change of `schemaname` after create;
- a value that names no existing definition, or a second value for a definition that already has one.

A value created without `schemaname` takes its definition's. The text of a value or default is not checked against `type`.

## Solutions

An import reads each `environmentvariabledefinitions/{schemaname}/environmentvariabledefinition.xml` (see
[Solutions](solutions.md) for the full rules):

- The definition row is found by `schemaname` without regard to case and updated, or created. It is a component of the
  solution (type 380) even when `solution.xml` does not list it, and it is layered like the other row components: a managed
  uninstall deletes it and its value; uninstalling an upper managed layer brings back the definition of the layer below and
  leaves the value as it is.
- An `environmentvariablevalues.json` beside it creates the value row, or overwrites the existing value (the file wins).
  Without that file, a value already in the organization, for example one set with `xrmd envvar set`, is kept. A value is not
  a component of its own.
- Labels in other languages, `iscustomizable` and elements xrmverse does not model are kept for the export.
- After the import, the job log has one warning for each definition left with neither a value nor a default, telling you to
  set one with `xrmd envvar set`.

An export writes each definition of the solution back as the same folder, with `environmentvariablevalues.json` when the
definition has a value row, and lists it as a root component of type 380. Export and import into another organization carry
definitions and values over unchanged, except the value of a Secret with `secretstore` 1, which never travels (see
[Secrets in solutions](#secrets-in-solutions)).

## Plug-ins

A plug-in gets `IEnvironmentVariableService` from its service provider:

```csharp
var variables = (IEnvironmentVariableService)serviceProvider.GetService(typeof(IEnvironmentVariableService));
var url = variables.RetrieveEnvironmentVariableValue("new_ServiceUrl");
```

`RetrieveEnvironmentVariableValue` returns the value row's `value`, else the definition's `defaultvalue`, else null. It reads
as the system user, so it works whatever the caller may read. An unknown schema name fails the plug-in with
`Environment variable '<name>' was not found.`; a definition of type Secret fails it too (see [Secret variables](#secret-variables)).

## Secret variables

A **Secret** variable keeps a token or a password that must not appear in a table, a log or a solution. A definition is a
secret when its `type` is 100000005 (Secret). Its `secretstore` column chooses where the value lives:

- `secretstore` 1: xrmverse keeps the value encrypted in the organization database. This is the supported store.
- `secretstore` 0 or empty: Azure Key Vault, as on Dataverse. xrmverse does not support it: reading such a variable is
  refused (see below) and `xrmd envvar set` refuses to set one.

The encryption uses the installation's secrets key, `XRMD_SECRETS_KEY`, like Git credentials do (see
[Security](../administrator/security.md#secrets-key-and-git-credentials)). An installation without the key refuses to write
a secret: `Environment variable '<name>' is a secret, and this installation has no secrets key (XRMD_SECRETS_KEY). Run 'xrmd server upgrade' to create it.`

### Writing a secret

Create, update and delete the value row as for any variable, with the Web API, the SDK or `xrmd envvar set`: send the text in
the `value` column of an `environmentvariablevalue` row whose definition is a Secret with `secretstore` 1. The server takes
the text out of the row, encrypts it and stores it apart; the `value` column stays empty, so a query, an export or an audit
never shows it.

- The text is kept exactly as sent: it is not trimmed. An empty or blank value is a 400 (`The value of the secret
  environment variable '<name>' cannot be empty.`); so is a Create of the value row without `value`, since the row would
  hold no secret. The longest secret is **2000** characters, the size of the `value` column; a longer one is a 400 that names
  the column's maximum, also when a plug-in of stage 10 or 20 lengthened it (`The value of the secret environment variable
  '<name>' is longer than 2000 characters.`).
- An Update without `value` keeps the secret. An Update that sets a secret clears the `value` column.
- A secret definition cannot have a default value (`Environment variable '<name>' is a secret: a secret cannot have a default value.`).
- While a value row exists, the definition's `type` and `secretstore` cannot change (`Environment variable '<name>' has a
  value: remove the value before changing its type or secret store.`).
- Only a Create, Update or Upsert of `environmentvariablevalue` writes the value. Any other way to put text in the column of
  a secret fails (`The value of the secret environment variable '<name>' can only be written by a Create, Update or Upsert of environmentvariablevalue.`).
  That includes pointing an existing row that holds plain text at a secret definition, and an Upsert by alternate key that
  gives neither the row's id nor the definition lookup.
- Pointing a value row to another definition without sending a new secret deletes the stored secret of the row, also when
  the new definition is a Secret too: set its value again. Deleting the row, or its definition, deletes it too.
- Plug-ins of stage 10 and 20 of the outer Create or Update see the text as the client sent it. Stage 40 steps, asynchronous
  steps, webhooks, the audit and the inner steps of `CreateMultiple`, `UpdateMultiple`, `UpsertMultiple` and Upsert never see it.
  Auditing cannot be switched on for `environmentvariablevalue`, so a change of a secret is not audited.

### Reading a secret

Nothing returns a secret through the tables: a read of the value row has an empty `value`. The one way to read it is the
action `RetrieveEnvironmentVariableSecretValue` (Web API action, or an `OrganizationRequest` of that name in the SDK), with
the parameter `EnvironmentVariableName` (String, the schema name, matched without regard to case). The response property
`EnvironmentVariableSecretValue` holds the text, or null when the variable has no value yet.

```bash
curl -X POST "$ORG/api/data/v9.2/RetrieveEnvironmentVariableSecretValue" \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"EnvironmentVariableName":"new_ApiToken"}'
```

The server checks the caller's privilege first, so a caller without it gets the same 403 for every name, existing or not.

| Answer | When |
|---|---|
| 403 | `Reading the value of a secret environment variable requires the System Administrator role or the prvXrmvReadEnvironmentVariableSecret privilege.` |
| 404 | `Environment variable '<name>' was not found.` |
| 400 | `Environment variable '<name>' is not a secret: read its value row instead.` |
| 400 | `Environment variable '<name>' keeps its secret in Azure Key Vault, which xrmverse does not support.` |
| 500 | `The secret of environment variable '<name>' cannot be decrypted (key changed?): set it again.` It never contains key material or text |

The privilege **`prvXrmvReadEnvironmentVariableSecret`** is not tied to a table. It is granted to no standard role; System
Administrator holds it. To let a service account read secrets, add it to the account's role with `AddPrivilegesRole` (the
same way as `prvXrmvGitSession`, see [Security](../administrator/security.md#secrets-key-and-git-credentials)).

**Plug-ins and custom workflow activities cannot read a secret**, neither through `IEnvironmentVariableService` nor by calling
the action: both fail with `Secret environment variables cannot be read by plug-ins in xrmverse; callers with the right
privilege use RetrieveEnvironmentVariableSecretValue.` A service that needs the secret calls the action from outside, with a
privileged identity.

### Secrets in solutions

A secret value never travels in a solution. An export writes a definition of type Secret with `secretstore` 1 without its
value (no `environmentvariablevalues.json`). An import of a solution whose value file sits beside such a definition is
refused before anything is written, with a 400 that names the path: `<path>: the value of the secret environment variable
'<name>' cannot travel in a solution; set it in each organization.` Set the value after the import with `xrmd envvar set`; a
re-import keeps it. A definition of `secretstore` 0 (Key Vault) imports and exports its value text as before, and reading it
stays refused.

### Secrets in the CLI

`xrmd envvar set <name>` asks for a secret's value at a hidden prompt, or reads it with `--stdin` (all of standard input, one
trailing newline removed and nothing else). A value given as an argument is refused with exit 2 (`Environment variable
'<name>' is a secret: type its value at the prompt or pass it with --stdin, never as an argument.`).
`xrmd envvar list` and `get` show `(secret, set)` or `(secret, not set)`, never the value; with `-o json`, `value` and
`effective` are null and `secret: true` with `set: true` or `false` tell the state. `xrmd server doctor` has the check
`envvarSecrets`: a warning when the key is missing, an error naming the variables that cannot be decrypted, else ok. The
check `envvarPlainSecrets` warns about the Secret variables whose value an earlier version stored as plain text in the
`value` column; it names them, never the text. Set each again with `xrmd envvar set <name>`: the new secret is encrypted and
the column is cleared.

```bash
xrmd envvar set new_ApiToken                      # asks for the value, without echo
printf '%s' "$TOKEN" | xrmd envvar set new_ApiToken --stdin
```

## The CLI

`xrmd envvar` lists the variables and sets their values over the Web API as the signed-in user (see [CLI](../administrator/cli.md#environment-variables)):

```bash
xrmd envvar list                                   # schema name, type, default value, current value
xrmd envvar get new_ServiceUrl                     # one variable, with the value in effect
xrmd envvar set new_ServiceUrl https://example.com # creates the value row or updates it
xrmd envvar unset new_ServiceUrl                   # deletes the value row: the default applies again
```

## Known limits

None of these is silent: each is refused with an explicit error or stated here.

- **No web admin page.** Set values with `xrmd envvar`, the Web API or the SDK.
- **No type validation.** A value or default is stored as text whatever `type` says; `valueschema` is stored and not checked.
- **Secret variables: xrmverse store only.** Azure Key Vault (`secretstore` 0) is not supported: reading such a variable and
  `xrmd envvar set` for it are refused, and the plug-in service refuses every Secret definition.
- **A secret is 2000 characters at most**, the size of the `value` column.
- **Plug-ins cannot read secrets.** Only a caller with `prvXrmvReadEnvironmentVariableSecret` (or System Administrator) can,
  through `RetrieveEnvironmentVariableSecretValue`.
- **Secret values do not travel in solutions.** xrmverse never exports a secret value and refuses to import one. Set it in
  each organization.
- **No audit of secret changes.** Auditing cannot be enabled on `environmentvariablevalue`.
- **The secrets key.** A secret cannot be read after the key is lost or changed: set it again. Back the key up with the database.
- **One value per definition.** xrmverse refuses a second value row for a definition. This follows how the feature is used;
  it was not observed on Dataverse.
- **Data source variables are stored, nothing more.** xrmverse has no connection references, so a Data source variable is a
  row with text that nothing resolves.
- **Type codes assumed.** The object type codes 380 and 381 are taken to equal the solution component types of the two tables,
  as for custom APIs; not verified on Dataverse. Basic User's read access is also our reading, not an observation.
- **Restore keeps the value.** When a layer is removed and the definition is restored from the layer below, only the
  definition is re-applied; the value row stays as it is.
- **Values travel with their definition**, except a Secret with `secretstore` 1 (see
  [Secrets in solutions](#secrets-in-solutions)). On Dataverse a current value is a solution component of its own (381) that can be
  left out of a solution, and Microsoft advises not to ship values. xrmverse does not track values as components: an export
  writes the current value whenever there is one, and an import of a file with a value replaces the target's value. Run
  `xrmd envvar unset` in the source organization (or remove `environmentvariablevalues.json` from the file) before moving a
  solution between environments that need different values. An upgrade whose new version has no value file leaves the old
  value in place, where Dataverse removes a value that came with the managed solution.
- **A value file needs its definition.** A solution whose `environmentvariabledefinitions/{name}/` folder holds only
  `environmentvariablevalues.json` is refused with a 400 naming the path.
- **`iscustomizable` of value files.** An export always writes `iscustomizable` "1" in `environmentvariablevalues.json` (an
  unmanaged export), so a value file whose `iscustomizable` was "0" comes back with "1".

## See also

- [Solutions](solutions.md)
- [Plug-ins](plugins.md)
- [CLI xrmd](../administrator/cli.md#environment-variables)
- [Security: the secrets key](../administrator/security.md#secrets-key-and-git-credentials)
- [Tables in every organization](system-tables.md)

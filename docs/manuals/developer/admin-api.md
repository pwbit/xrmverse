# Admin API

[← Developer manual](README.md)

## Introduction

The Admin API is an HTTP API for running an xrmverse installation: health, logs, organization databases, backups, schema
files, cascade deletes and migrations. It has no Dataverse equivalent (in Dataverse these tasks belong to the Power Platform
admin center); the `xrmd` CLI and the web admin call it for you.

| Item | Value |
|---|---|
| Base path | `/admin`, on the same host and port as the Web API |
| Authentication | A valid token **and** the System Administrator role |
| Error format | The same JSON error format as the Web API |
| Related route group | `/authoring/workflows` (see [The authoring API](#the-authoring-api)) |

## Access

| Caller | Answer |
|---|---|
| No token | 401 |
| Valid token without the System Administrator role | **403 with code `0x80040220`** ("The Admin API requires the System Administrator role.") |
| System Administrator | The route's answer |

`/admin/health` is admin-only too, which is why `xrmd server status` needs a profile. For an unauthenticated liveness probe
use `GET /healthz` (as the Docker health check does; see [Observability](../administrator/observability.md)).

## Routes

### Health and logs

| Route | Purpose |
|---|---|
| `GET /admin/health` | `{status, ...}`, with `sdkMode` (`standard` in an organization on the Microsoft SDK, `none` in an [organization on the xrmverse SDK](../administrator/microsoft-sdk.md#organizations-on-the-xrmverse-sdk)) and `sdkVersion` (null in an organization on the xrmverse SDK); **503** when the status is `Unhealthy`, 200 otherwise |
| `GET /admin/organization/profile`, `PUT /admin/organization/profile` | The kind of the organization, `{kind}`: `development`, `test`, `production` or null (not set). `production` is refused (409) while a solution is bound to a Git repository. See [The Git binding routes](#the-git-binding-routes) |
| `GET /admin/doctor` | Self-checks (configuration, authentication, migrations, the file store, plug-ins, and per Git binding the credential, the remote, branch protection and the commit queue) |
| `GET /admin/logs?level=&since=&take=` | Recent log entries from an in-memory ring buffer (`take` 1 to 1000) |

### Organizations and backups

| Route | Purpose |
|---|---|
| `GET /admin/orgs`, `POST /admin/orgs`, `DELETE /admin/orgs/{database}` | Organization databases |
| `POST /admin/orgs/{database}/backup`, `POST /admin/orgs/{database}/restore` | Backup and restore |

`GET /admin/orgs` answers an array with one row per organization database: `name`, `database`, `schemaVersion`, `served`
(true for the database of the process that answers) and `sdkMode`, the SDK recorded in the database: `standard` (the
Microsoft SDK), `none` (the xrmverse SDK), or null when it has no record (a schema of an earlier release, a database made by
`POST /admin/orgs` that no process has served yet, or an organization on the xrmverse SDK that has not started). A value this
build does not know is returned as stored. See [Fixed at creation](../administrator/microsoft-sdk.md#fixed-at-creation); `xrmd org list`
prints the rows.

### Schema, solutions and security

| Route | Purpose |
|---|---|
| `GET /admin/schema`, `POST /admin/schema/apply?dryRun=` | Export and apply a schema file. **`dryRun` defaults to true** (pass `dryRun=false` to write); rejections are a 400 with the plan |
| `DELETE /admin/solutions/{uniquename}?cascade=true` | Cascade delete of a solution (`cascade=true` is required) |
| `GET /admin/hierarchy-security`, `PUT /admin/hierarchy-security` | The manager hierarchy security model: `{enabled, depth, excludedTables[]}`. `PUT` takes any of the three: the parts given replace the current ones (`excludedTables` replaces the whole list). An unknown table or a depth outside 1 to 100 is a 400 and nothing is written. See [Security](../administrator/security.md#hierarchy-security) |

### Migration from Dataverse

See [Migrating from Dataverse](../administrator/migration.md) for the whole process.

| Route | Purpose |
|---|---|
| `POST /admin/migrate/packages`, `PUT /admin/migrate/packages/{id}/chunks/{n}`, `POST /admin/migrate/packages/{id}/complete`, `GET`/`DELETE /admin/migrate/packages/{id}` | Chunked upload of a migration package (chunks of at most 8 MiB, 413 beyond; `complete` takes `{chunks, sha256}`). See [Migrating from Dataverse](../administrator/migration.md#import-on-the-server) |
| `POST /admin/migrate/runs`, `GET /admin/migrate/runs`, `GET /admin/migrate/runs/{id}` | Start (`{packageId` or `serverPath, passphrase, users, options}`, 202; options `strict`, `strictLookups`, `baseCurrencyMap`, `keepPackage`, `verifySample`), list (latest 20) and read migration runs |
| `GET /admin/migrate/runs/{id}/report` | The run's report: tables, issues, nulled lookups, users by action, phase timings. See [Migrating from Dataverse](../administrator/migration.md#report) |
| `POST /admin/migrate/runs/{id}/cancel`, `/resume`, `/finalize` | Cancel a queued (200) or running (202) run; resume a failed or cancelled run with `{passphrase}` (202); finalize a run that will not finalize on its own, `{keepPackage}` (200). A state that does not allow it is a 409 |
| `POST /admin/migrate/runs/{id}/activate` | Switch back on the business logic a finalized run left off: `{all: true}` or `{ids: [...]}`, with `dryRun`; 409 until the run is finalized. See [Migrating from Dataverse](../administrator/migration.md#xrmd-migrate-activate) |

## The authoring API

Workflow authoring as code has its own route group, `/authoring/workflows`, beside the Admin API on the same host and port
(see [Workflow authoring as code](workflow-authoring.md)).

| Item | Rule |
|---|---|
| Authentication | A valid token (401 without one), **no role required** |
| Authorization | Every operation is a request as the caller: the Dataverse privileges on `workflow` decide ([Security](../administrator/security.md#classic-workflows)) |
| Errors | The Web API error envelope |

`/admin` stays for System Administrators.

| Route | Purpose |
|---|---|
| `POST /authoring/workflows/apply?dryRun=&solution=&activate=` | Body: the YAML (`text/yaml`, at most 1 MiB). **`dryRun` defaults to true**, as for `POST /admin/schema/apply`. 200 with `{ id, name, action, state, stateChanged, assumedShapes, errors }`; 400 with the same body when `errors` is not empty (nothing is written) |
| `GET /authoring/workflows?kind=&entity=` | The list: `id`, `name`, `kind`, `entity`, `mode`, `state`, `unsupportedSteps` |
| `GET /authoring/workflows/{nameOrId}?format=yaml\|xaml` | The process as YAML (`text/yaml`, the default) or its XAML (`text/xml`); a process with no YAML form is a 400 with the reasons |
| `POST /authoring/workflows/{nameOrId}/activate`, `/deactivate` | Change the state; the response is the summary after |

### The Git binding routes

The route group `/authoring/git` binds an unmanaged solution to a Git repository (see
[Git-connected solutions](solutions.md#git-connected-solutions)). A valid token is
required; authorization is by route. A credential is never returned.

| Route | Purpose |
|---|---|
| `GET /authoring/git/bindings`, `GET /authoring/git/bindings/{solution}` | Status: `{solution, remote, host, branch, folder, appFile, credential: {kind, set, keyId}, session, createdOn, createdBy}` (`session` is the status of the open edit session, or null; `appFile` is null when none was set). System Administrator or a holder of `prvXrmvGitSession`, else 403 |
| `PUT /authoring/git/bindings/{solution}` | Create the binding (201): `{remote, host?, branch?, folder?, appFile?, credential}` (`appFile` is a relative repository path ending with `.yaml`, no `..`, at most 400 characters; else 400); `credential` is `{kind: "token", token}` or `{kind: "githubApp", appId, installationId, privateKey}`. Administrator only. 400 for an invalid value; 409 for a managed, unknown or system solution, a solution already bound, a production organization or no `XRMD_SECRETS_KEY` |
| `DELETE /authoring/git/bindings/{solution}` | Unbind (204); 404 when not bound; 409 while a session is active. Administrator only |
| `PUT /authoring/git/bindings/{solution}/credential` | Replace the credential (body `{credential}`); returns the status. Administrator only; 400 for an invalid credential; 404 when not bound; 409 without `XRMD_SECRETS_KEY` |
| `POST /authoring/git/bindings/{solution}/checks` | Propose the required checks file: write the CI file of the host to the branch `xrmverse/checks` and open the pull request "xrmverse: solution checks". Administrator only. 201 `{solution, state: "opened", branch, path, pullRequest}`; 200 with `state: "alreadyOpen"` and that pull request (updated by one commit when its file was out of date), or `state: "inPlace"` when the bound branch holds the file already; 404 when not bound; 409 when `xrmverse/checks` exists without an open proposal, when the proposal of another branch of the repository is open (the message names that pull request and its target branch: merge or close it first), or the host refuses; 503 when the host cannot be reached |
| `GET /authoring/git/events?solution=&top=` | The Git events, newest first (`top` default 100, at most 1000). Administrator only |

The same group runs the edit sessions of a bound solution (see [Edit sessions](solutions.md#edit-sessions)):

| Route | Purpose |
|---|---|
| `POST /authoring/git/sessions/{solution}` | Start a session (201, the status below). System Administrator or a holder of `prvXrmvGitSession`, else 403. 404 when not bound; 409 for a production organization, a branch that is not protected on the host ("protect {branch} first"), a host that cannot confirm it, or an open session (names its owner and start time); 503 when the host cannot be reached |
| `GET /authoring/git/sessions/{solution}` | The status of the open session, else of the last one. Same callers as start, or the owner of that session (who needs no privilege); 404 when the solution is not bound or never had a session; 403 to any other caller, also when the solution is not bound or has no session |
| `POST /authoring/git/sessions/{solution}/finish?withConflicts=true\|false` | Finish (202 `{solution, state: "finishing", branch, withConflicts}`, again 202 while it is finishing). The owner or a System Administrator, else 403 (also when the solution is not bound or has no open session); 404 (to an administrator) without a session; 409 when the newest snapshot holds a secret or `withConflicts` differs from the running finish; 400 for a bad `withConflicts`. The outcome (pull request, conflicts, refusal) is read from the status |
| `GET /authoring/git/sessions/{solution}/cancel-plan` | What a cancel would do: `{restored, changed, deleted, kept, dataLoss, mainCommit}`. The owner or a System Administrator, else 403; 409 when the session is not `active` |
| `POST /authoring/git/sessions/{solution}/cancel` | Cancel (200 `{solution, state: "cancelled", plan}`): body `{expectedDataLoss: [{table, column?, rows?}], mainCommit?}`. `expectedDataLoss` is required (`[]` when the plan drops nothing); `mainCommit` is the one of the plan, and the cancel is refused when the bound branch moved. The owner (who also needs `prvImportCustomization`, else 403 before the cancel starts, and the delete privileges of what the plan deletes, else 403 with nothing changed) or a System Administrator. 409 for a session that is `finishing` or already `cancelling`, for a component of the import or the deletes that another open session holds (before anything changes), or a plan that is not the confirmed one: the body then is `{error, plan}` with the fresh plan. Atomic: a failure changes nothing and puts the session back to `active` with a fixed `lastError`; only a stop of the server during a cancel leaves it `cancelling`, which only a System Administrator can break |
| `POST /authoring/git/sessions/{solution}/break` | Break the lock (200 `{solution, state: "broken", previousOwner, previousOwnerId, branch}`). Administrator only (it also ends a `cancelling` session); 404 without an open session |

The session status is `{solution, owner, ownerId, startedOn, branch, baseCommit, state, pending, held, failed, lastError, pullRequest, conflicts, withConflicts}`:
`state` is `active`, `finishing`, `cancelling`, `finished`, `cancelled` or `broken`; `pending`, `held` and `failed` count the queued commits (a commit
waits as `pending`, is `held` when a secret was found and `failed` when the host refused it or a push by someone else was
found; a held commit no longer counts once a later snapshot is committed clean or found unchanged); `lastError` is a
fixed text, never a host's answer; `conflicts` is an array of paths (null when none);
`pullRequest` is the URL once the pull request is open (null when the session ended without changes). An `active`
session whose finish was refused shows its `conflicts` or `lastError`. `checksRequired` says whether the host requires the check `xrmverse-solution-checks` on the bound branch (`true`, `false`, or `null` when the host cannot tell, always for GitLab); it is cached for 60 seconds and left out with `?checks=false`. xrmverse has no route that merges a pull request.

The lock queries need `prvReadSolution` (or System Administrator) and are for the designers of any customizer:

| Route | Purpose |
|---|---|
| `GET /authoring/git/sessions` | The open sessions (`active`, `finishing`, `cancelling`), oldest first: `[{solution, owner, ownerId, startedOn, state}]` |
| `GET /authoring/git/locks/{componentType}/{objectId}` | Whether an open session locks the component, directly or through its table: `{locked, solution, owner, mine, state}`; `mine` is true when the caller owns that session and may change the component (false while it is `cancelling`); `state` is the session's state (null when not locked) |

While a session is open, a change to a locked component by anyone but the owner, the commit worker or the cancel of that session is a 409 "the solution {name} is in an edit session of {owner}" on every route that changes it, for System Administrators too; see [The lock](solutions.md#the-lock).

The kind of the organization is in the Admin API: `GET` and `PUT /admin/organization/profile` with `{kind}`
(`development`, `test`, `production` or null for not set). `PUT` with `production` is a 409 while a solution is bound
("unbind first"); a change writes an `organizationKind` event.

### Naming a process

- A name that contains `/` must be given by its id.
- A name that matches several processes is a 400 listing their ids.
- An unknown name or id is 404.

## See also

- [CLI xrmd](../administrator/cli.md), which calls these routes
- [Multiple organizations](../administrator/multiple-organizations.md)
- [Observability](../administrator/observability.md)

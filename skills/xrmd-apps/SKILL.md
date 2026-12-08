---
name: xrmd-apps
description: Build a complete model-driven app (tables, columns, forms, views, security roles, navigation) from a description by writing one app definition file and turning it into a solution with xrmd solution build, then importing it. Use this whenever someone says "build me an app", "create a CRM for...", "make a project tracker / helpdesk / inventory app", "model-driven app from a description", wants tables with forms, views and roles in one go, or wants an app definition kept in git, or wants to take over an app made in the web admin, or to bring an app.yaml in step with changes made there, even if they never say "solution".
---

# xrmd: apps from a definition

You write one YAML file (`app.yaml`, the **app definition**). `xrmd solution build` turns it into a standard unmanaged
solution, offline. `xrmd solution import` brings the solution into an organization. Nothing is created in an
organization except by that import. The full list of keys, the reference example and the basic privileges are in
[references/app-yaml.md](references/app-yaml.md): read it before writing the file.

This skill builds into an **empty organization** (a new one), **extends an organization that already holds tables** (see
"Existing organizations" below), **takes over an app made elsewhere** (`xrmd solution describe`) and **keeps `app.yaml` and
the web admin in step** (`describe --sync`, `app.lock`). See "An app that already exists" below.

## Working with xrmd (all skills)

- Every command runs as the signed-in profile's user. `-o json` for parseable output; `--profile <name>` selects the
  organization.
- `xrmd <group> <command> --help` is the truth when an option is unclear.
- Exit codes: 0 ok, 1 unexpected/declined, 2 usage or invalid definition, 3 authentication or privilege, 4 not found,
  5 rejected (for `build`: a component the layout cannot carry; for an import: its log is printed), 6 unreachable,
  9 differences (`build --diff`, an `--import` refused because of drift, `describe --sync` with a conflict left).

## Workflow

1. **Model first, and confirm it.** From the description, list the tables, their columns (with type), the lookups between
   tables, the roles with what each may do, and the navigation. Show it to the user as one short table and wait for
   their answer before writing the file. Use a publisher prefix of the user's choice (not a Microsoft one).
2. **Write `app.yaml`** following the reference. Use only the column types the reference lists. Then check it:

   ```bash
   xrmd solution build app.yaml --check          # offline; repeat until clean
   xrmd solution build app.yaml --check -o json  # { "errors": [ { line, column, message } ] } on exit 2
   ```

   An error reads `<full path of the file> line 12, column 7: ...`: fix that line and run it again.
3. **An empty organization.** If the user has none, create it (skill `xrmd-server`): `xrmd server org add <name> --dir <dir>`.
   Do not use `xrmd apply` or `xrmd table` to create anything for the app: not in a shared organization, and not in a new
   one either. The only ways in are `solution build` and `solution import`.
4. **Build, import, publish:**

   ```bash
   xrmd solution build app.yaml --folder ./src/ProjectTracker --out ./ProjectTracker.zip
   xrmd solution import ./ProjectTracker.zip
   xrmd solution publish
   ```

   `build` prints the solution, version, folder, zip and the number of tables, forms, views, roles and apps. A second
   build of the same definition gives the same ids, so importing again updates in place.
5. **Verify:**

   ```bash
   xrmd table list --custom                      # the tables exist
   xrmd solution list                            # the solution is installed
   ```

   Smoke test **once per role**: add a test user for each role (skill `xrmd-security`: `xrmd user add --object-id <entra-oid> --name "Test Member"` for an Entra identity, `xrmd role assign <role> --user <id>`; on a server with `Auth:Mode=Local`, then `xrmd idp user set-password <user> --password-stdin` gives the user a local credential),
   sign in with a profile of that user, then create and read one record:

   ```bash
   xrmd data import ac_task --file one-task.json --format json --profile member-test
   xrmd data query --odata "ac_projects?\$select=ac_name&\$top=5" --profile member-test
   ```

   A role must succeed where its privileges allow and fail where they do not (for example a member cannot create a
   project). The app appears in the app picker of the web client for users with one of the app's roles only.
6. **Commit the folder** (`./src/ProjectTracker`) to git. To deploy elsewhere, import the same zip into the other
   organization (`xrmd solution import ./ProjectTracker.zip --profile test`); the folder also works with
   `xrmd solution pack`, `diff` and `sync` (skill `xrmd-solutions`).

## Existing organizations

When the organization already has the tables the app uses (`account`, a table of another solution), the definition says
so with `existing: true` and adds only what is new. Read "Existing organizations" in the reference first.

1. **Mark only what you did not create.** `existing: true` is for a table that is in the organization and that this
   solution did not create. Never mark a table new that the organization already has: the build refuses it ("The table
   'x' exists in the organization: mark the table 'existing: true'"). An existing table holds only new columns (with the
   publisher prefix), forms and views; it cannot redefine its labels, ownership, flags or primary name.
2. **Always build with the organization's profile.** A current profile alone builds offline; the organization is read only
   when `--profile` is given:

   ```bash
   xrmd solution build app.yaml --profile acme-prod --check     # resolves the references online, writes nothing
   xrmd solution build app.yaml --profile acme-prod --diff      # compares the build with what the organization has
   ```

   `--diff` needs an explicit `--profile` (exit 3 without; the current profile is not used) and cannot be combined with `--check` (exit 2). It lists each component
   as `+` added, `~` changed or `-` notDefined (`-o json`: `added`, `changed`, `notDefined`); exit 9 when there are
   differences, 0 when the build equals the organization. Both are read-only.
3. **Show the diff to the user and import only after their yes.** Then build with `--profile <org> --folder/--out` and
   `xrmd solution import` as usual.
4. **`notDefined` means only in the organization.** The definition does not define it and the import will not delete it.
   Nothing is ever deleted by an import. A column removed from an existing table shows as `changed <table>`, not as
   `notDefined`; it stays in the organization too.
5. **Never cascade-delete an extension solution.** `xrmd solution delete --cascade` of a solution that extends a custom table
   can delete that table and its data (see the known issue "Cascade delete of an extension solution deletes a custom table that
   only `Default` holds" in `docs/known-issues.md`). Delete its components one by one instead.
6. **Never edit a managed solution.** Extend a table of another solution with your own solution; do not change the other
   one.

An import that extends a table of another solution can end with one warning about kept settings: the column is added and
nothing is lost.

## An app that already exists

Use this section whenever an `app.yaml` and an organization may have drifted apart (someone used the web admin), or when
there is no `app.yaml` yet for an app that exists. Every command here needs an explicit `--profile <org>`; the current
profile is not used (exit 3 without).

### Start of every session on an existing app

```bash
xrmd solution describe ProjectTracker --profile acme-prod --sync app.yaml --dry-run   # the plan, nothing written
xrmd solution describe ProjectTracker --profile acme-prod --sync app.yaml             # pull what changed only in the organization
```

`--sync` compares, per component, the organization (O), the build of `app.yaml` (Y) and `app.lock` next to it (L, the
last import):

| Result | Meaning | What happens |
|---|---|---|
| in step | O equals Y | nothing to do; `app.lock` records it |
| pulled | changed only in the organization (O differs from L, Y equals L) | the component replaces the one in `app.yaml` (a deletion removes it) |
| pushed | changed only in `app.yaml` (Y differs from L, O equals L) | left for `build --import` |
| conflict | changed on both sides, or any difference when there is no `app.lock` | neither side is written; exit 9 |

- **Conflicts are per component** (two changes to the same form are a conflict). A pull is also held as a conflict when
  its table or app, or one of its parts, is a push or a conflict. Show every conflict to the user and let them decide:
  keep the organization's version (edit `app.yaml` to it; `describe <solution> --profile <org> --out /tmp/org.yaml`
  shows it) or keep `app.yaml`'s (the import then needs `--overwrite`, see below). Sync again afterwards.
- `--sync` rewrites `app.yaml` in canonical form: **comments are not kept** (and key order is the writer's). Tell the user
  before the first sync of a file with comments they care about; the file is in git, so the change is visible.
- A component deleted only in `app.yaml` is reported as a push every time, also after `build --import` (`app.lock` keeps
  its entry): an import never deletes. Delete it in the organization to settle it.
- A pulled deletion that leaves a dangling reference (a deleted table that a form still uses) fails the whole sync with
  exit 2 and writes nothing: fix the reference in the organization, or in `app.yaml`, and sync again.
- Components that `describe` cannot hold (see "Kept" below) are not in the plan: they stay as they are.

### End of the session: diff, the user's yes, import

```bash
xrmd solution build app.yaml --profile acme-prod --diff     # + added, ~ changed, - not defined, ! drift
xrmd solution build app.yaml --profile acme-prod --import   # build, import, publish, write app.lock
```

- `!` is drift: the component changed in the organization since the last import (`app.lock`) and the build would
  overwrite it. `--import` refuses (exit 9, nothing imported) while any component it would change has drifted.
- **Show the diff and import only after the user's yes.** **Never pass `--overwrite` without the user's explicit yes**,
  after showing them the `!` components: it overwrites what was changed in the web admin.
- `build --import` imports through the same code path as `solution import` (synchronous), publishes, and writes `app.lock`
  right after the import, before the publish. It is not combined with `--check` or `--diff` (exit 2). Without an
  `app.lock` it is a first import: it says so on stderr and writes one.
- `app.lock` (next to `app.yaml`, commit it with the file) holds the solution, the organization's id (`organizationId`)
  and host (and port), and one digest per component, never secrets or data. A lock of another solution, or of an
  organization with another id, is exit 2 ("app.lock is for {host} (organization {id}) ...": delete it to start from the
  new organization).

### Take over an app made elsewhere

```bash
xrmd solution describe ProjectTracker --profile acme-prod --out app.yaml   # --force replaces an existing file
```

`describe` writes the definition with the real ids (`id:` keys), so the next build updates the forms, views and roles
in place instead of adding copies. It only reads the organization. It writes only what **round-trips exactly** (building
the written component gives the organization's component back); anything else is listed on stderr (`-o json`: `kept` and
`rewritten`) and left out:

- **kept `<component>: <reason>`**: not in `app.yaml`, untouched in the organization (an import never deletes). Typical:
  a form with an event handler, a web resource control or a hidden field; a view made in the web admin with a default
  flag; the default view of an `existing` table; a second main form; a role with a privilege the format cannot hold;
  columns of web-admin tables that do not round-trip. Tell the user what was kept: it is not part of the definition.
- **rewritten `<view>`**: a generated view (quick find, lookup, associated) that the build writes differently; the next
  import replaces it.
- A table of the solution that does not round-trip whole (typical for tables made in the web admin table designer) is
  described as `existing: true`; its columns that do not round-trip stay out and are referenced from the organization.
  Its forms then label organization columns with the organization's display names at build time.
- `describe` writes the solution's one app (an app module comes into an organization only through a solution import, and
  has no `id:`: its unique name is its identity). A solution with no app, or an app the definition cannot hold (its
  navigation shows a kept table, its name lacks the publisher prefix), is exit 2 ("cannot be described") and nothing is
  written; a second app is kept.
- A managed solution is exit 2 ("is managed: describe the unmanaged solution that layers on it").

Then check, with the user: `xrmd solution build app.yaml --profile acme-prod --diff`. It should show nothing added (`+`)
or changed (`~`) except the generated views listed as rewritten; the kept components show as not defined (`-`). The
first import after describe also regenerates the layout ids inside forms (tabs, sections, cells); they are not part of
what a diff compares (`--diff` decides per component, from the digests `app.lock` records). The first `build --import`
writes `app.lock`.

## Rules

- **Never `xrmd apply` or `xrmd table` for an app's components in a shared organization.** Only `solution build` and
  `solution import`: that is how forms, views, roles and the app stay in one solution that can be deployed again.
- Confirm the data model with the user before writing the file, and show any change to it before rebuilding.
- Edit the definition, not the generated folder: the folder is rewritten by the next build.
- On an app that exists: start with `describe --sync`, end with `build --profile --diff`, the user's yes, then
  `build --profile --import`. Never `--overwrite` without the user's yes.
- Rebuild and reimport updates forms, views, roles and the app in place. **Renaming** a view, a role or a form key creates
  a new component and leaves the old one in the organization; tell the user, and delete the old one only if they agree.
- An import never deletes a component: removing a table, column, view, role, form or app from the definition does not remove it from
  the organization. It does overwrite what the definition defines: the privileges of a role (the role keeps exactly the privileges of
  the file), the site map, the forms and the views (rewritten as the file has them).
- Use invented names in examples (`acme`, `example.com`); never put real customer data in a definition.

## What this version does not build

Business rules, business process flows, charts and dashboards, form scripts and web resources, plug-ins and workflows
(use skill `xrmd-extensions`), many-to-many relationships, activity tables, calculated, rollup and formula columns,
column types other than string, memo, int, decimal, money, bool, datetime, choice and lookup, labels in several
languages, several main forms per table. Say so when the user asks for one of them: the definition refuses it with
"not supported in app definitions yet" and the app can be extended afterwards with another solution.

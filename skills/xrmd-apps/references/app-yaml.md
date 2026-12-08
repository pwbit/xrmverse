# The app definition (`app.yaml`)

One file describes one solution: tables, forms, views, security roles and the model-driven app. `xrmd solution build`
turns it into an unmanaged solution (an unpacked folder and/or a zip). The reader is strict: every key must be known,
types are checked, nothing is ignored, and each error names the line and column.

## Keys

`solution` (required)

| Key | Meaning |
|---|---|
| `name` | unique name of the solution |
| `displayName` | display name |
| `version` | 2 to 4 numbers separated by `.` (each 1 to 5 digits), such as `1.0.0.0` |
| `publisher` | `{ uniqueName, displayName, prefix, optionValuePrefix }`, all four required. `uniqueName`: letters, digits and `_`, starting with a letter, at most 64; one starting with `microsoft`, or `dynamics365`, is refused. `prefix`: 2 to 8 lowercase letters or digits, starting with a letter; the Microsoft prefixes `msdyn`, `msdynce`, `msdynmkt`, `mspp` and `adx` are refused. `optionValuePrefix`: 10000 to 99999 |

`choices` (global choices, optional): `name`, `label`, `description`, `options: [{ value, label }]`. Values start at the
publisher's `optionValuePrefix` times 10000 (for 12000: 120000000).

`tables`: each has `name`, `schemaName`, `label`, `pluralLabel`, `description`, `ownership` (`user` or `organization`),
`hasNotes`, `hasActivities`, `isValidForQueue`, `primaryName` (`{ name, schemaName, label, description, maxLength, autoNumberFormat }`),
`columns`, `forms`, `views`. Every one is built, as `xrmd apply` would: `schemaName` (the casing of the table and of its privilege
names; default: the logical name), `description`, and the three flags. A table that has a `quickCreate` form is quick-create
enabled (an `existing` table is not: see below).

- Column keys: `name`, `schemaName`, `type`, `label`, `description`, `maxLength`, `autoNumberFormat`, `precision`, `choice` (name of a global choice),
  `options`, `target` (lookups). A `money` column takes the server's range, also negative amounts (up to 922337203685477 either way). Types built today: `string`, `memo`, `int`, `decimal`, `money`, `bool`, `datetime`,
  `choice`, `lookup`. A known schema type that is not built (`choices`, `customer`, `file`, `image`) is refused with "'x' is not supported in app definitions yet" (here `The column type 'x' (column 'table.column') is not supported in app definitions yet.`); a type the schema reader does not know gets the schema reader's own error.
- A lookup `target` is a table of the definition or one of `account`, `contact`, `systemuser`, `team`, `businessunit`.
  Its relationship is named `{table}_{column}_{target}` (for `ac_task.ac_projectid` to `ac_project`:
  `ac_task_ac_projectid_ac_project`), at most 100 characters (a longer one is refused). A subgrid must name it.
- Tables and columns also accept the keys of the schema YAML that this format does not build: `manyToMany`
  (tables), `calculated`, `rollup`, `formula`, `maxSizeInKB`, `canStoreFullImage` and `primary` (columns), activity and elastic tables. They are refused, never ignored.
- System columns usable in forms and views: `statecode`, `statuscode`, `createdon`, `modifiedon`, `createdby`,
  `modifiedby` and, on user-owned tables, `ownerid`.
- `forms.main.tabs[]`: `label`, `sections[]`. A section has `label`, `columns` (1 to 4, default 1) and either `fields`
  (a list of columns) or `subgrid: { table, relationship, view }`, never both. The subgrid view is a view of the
  subgrid's table, by name.
- `forms.quickCreate.fields`: the columns of the quick create form.
- `id:` keys (optional, written by `xrmd solution describe`): `forms.main.id`, `forms.quickCreate.id`, `views[].id` and `roles[].id`
  are the GUID of that component in the organization, and a table has `ids: { quickFind, lookup, associated }` for its three
  generated views. A given id replaces the derived one for that component only, so the import updates the component the
  organization has instead of adding a copy. Any form `Guid.Parse` reads is accepted, the writer emits lower case with
  hyphens; the empty GUID is refused, and so is a second component with the same id ("id '...' is already used by ..."). An
  existing table (`existing: true`) takes no `ids:` (refused): it keeps its own quick find, lookup and associated views. Its
  forms and views take `id:`. The app has no `id:`: an app and its site map are matched by the app's unique name.
- `views[]`: `id` (optional), `name`, `columns`, `filter`, `sort`. The first view is the default. `filter` maps a column to a value (equal),
  to an operator map, or `statecode: active|inactive` (`statecode` also takes an operator map, such as `{ eq: 0 }`). An
  operator map holds exactly one operator: `eq`, `ne` (one value), `in` (a list, at least one value), `null`, `not-null`
  or `eq-userid` (these take `true`; `eq-userid` applies to a lookup to `systemuser`, such as `ownerid`: the current
  user). Values are typed: `int`, `choice`, `statecode` and `statuscode` columns compare with numbers, a lookup with an id (a GUID),
  a `bool` column with `true` or `false`, a `datetime` column with an ISO date (`2026-12-31` or `2026-12-31T08:00:00Z`). `sort[]`: `{ column, descending }`.
- Generated for every table, besides the views you write: the quick find view, the lookup view and the associated view.
  They are the defaults of their query types (quick find, lookup, associated).
- An organization-owned table accepts only the `organization` depth in roles and has no `assign` and `share` privilege (naming
  one is refused; `all` leaves them out).

`roles[]`: `id` (optional), `name` and `privileges`, a map of table to `create`, `read`, `write`, `delete`, `append`, `appendTo`,
`assign`, `share` (each one of `user`, `businessUnit`, `parentChildBusinessUnit`, `organization`) or `all: <depth>`. What a table
allows follows the privilege catalog: `account`, `contact` and the user-owned tables of the definition take every right at every
depth; `systemuser`, `team` and `businessunit` have no `assign` and `share` and no `user` depth; an organization-owned table has
the `organization` depth and no `assign` and `share`. `all` grants every right the table has.

`app`: `name` (unique name, with the publisher prefix), `displayName`, `roles` (names of defined roles: who sees the
app), `navigation[]` of `{ area, groups: [{ group, items: [table, ...] }] }`; an item is a table of the definition or one of `account`, `contact`, `systemuser`,
`team`, `businessunit`.

Names of views, roles, areas and groups are compared ignoring case. Labels are in one language. These keys are refused
with "'x' is not supported in app definitions yet" (for a table or column the message adds the name, such as
`'manyToMany' (table 'ac_project') is not supported in app definitions yet.`): at the top of the document `existing`; on a table `manyToMany`; on a column `calculated`, `rollup` and `formula`; on the
app `lock` and `dashboards`. (`describe` and `lock` are a command and a file, not keys: at the top they are unknown keys.)

## Basic privileges added to every role

Every role gets, besides what the definition grants, the privileges a model-driven user needs: **Read on `systemuser`**
and **Read on `appmodule`**, always written at organization depth. A lower `read` on `systemuser` in a role is raised to
organization depth (the importer refuses a lower one). `appmodule` cannot be named in `roles` (it is not a standard table
for definitions). Do not write them in `roles`.

## Ids and rebuilding

Every id (forms, views, roles, the app, the site map) is derived from the publisher prefix and the component's name, unless
the definition gives one with an `id:` key (see "Real ids from `describe`" below). Building the same definition twice gives
the same ids, so importing again **updates** in place and never adds copies. Renaming a view, a role or a form key gives it
a new id when it has no `id:`: the import adds a new component and the old one stays in the organization until you delete
it. A component with an `id:` keeps it through a rename (the same component, a new name). The layout ids inside a form (tabs,
sections, cells) are always derived from the form's key.

## Reference example

```yaml
# The reference app definition of X.15a: a project tracker (publisher acme).
solution:
  name: ProjectTracker
  displayName: Project Tracker
  version: 1.0.0.0
  publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
choices:
  - name: ac_projectstatus
    label: Project Status
    options: [{ value: 120000000, label: Planned }, { value: 120000001, label: Running }, { value: 120000002, label: Done }]
tables:
  - name: ac_project
    label: Project
    pluralLabel: Projects
    ownership: user
    primaryName: { name: ac_name, label: Name, maxLength: 200 }
    columns:
      - { name: ac_status, type: choice, choice: ac_projectstatus, label: Status }
      - { name: ac_startdate, type: datetime, label: Start date }
      - { name: ac_budget, type: money, label: Budget }
      - { name: ac_contactid, type: lookup, target: contact, label: Customer contact }
    forms:
      main:
        tabs:
          - label: General
            sections:
              - label: Details
                columns: 2
                fields: [ac_name, ac_status, ac_startdate, ac_budget, ac_contactid, ownerid]
          - label: Tasks
            sections:
              - label: Tasks
                subgrid: { table: ac_task, relationship: ac_task_ac_projectid_ac_project, view: Open Tasks }
      quickCreate: { fields: [ac_name, ac_startdate] }
    views:
      - name: Active Projects
        columns: [ac_name, ac_status, ac_startdate, ownerid]
        filter: { statecode: active }
        sort: [{ column: ac_startdate, descending: true }]
      - name: All Projects
        columns: [ac_name, ac_status, ac_budget]
        sort: [{ column: ac_name }]
  - name: ac_task
    label: Task
    pluralLabel: Tasks
    ownership: user
    primaryName: { name: ac_name, label: Name }
    columns:
      - { name: ac_projectid, type: lookup, target: ac_project, label: Project }
      - { name: ac_duedate, type: datetime, label: Due date }
    forms:
      main:
        tabs:
          - label: General
            sections:
              - label: Details
                fields: [ac_name, ac_projectid, ac_duedate, ownerid]
      quickCreate: { fields: [ac_name, ac_projectid] }
    views:
      - name: Open Tasks
        columns: [ac_name, ac_duedate, ownerid]
        filter: { statecode: active, ac_duedate: { not-null: true } }
        sort: [{ column: ac_duedate }]
      - name: My Tasks
        columns: [ac_name, ac_projectid, ac_duedate]
        filter: { ownerid: { eq-userid: true } }
roles:
  - name: Project Manager
    privileges:
      ac_project: { all: organization }
      ac_task: { all: organization }
  - name: Project Member
    privileges:
      ac_project: { read: organization, appendTo: organization }
      ac_task: { create: user, read: user, write: user, append: user, appendTo: organization }
app:
  name: ac_ProjectTracker
  displayName: Project Tracker
  roles: [Project Manager, Project Member]
  navigation:
    - area: Work
      groups:
        - group: Projects
          items: [ac_project, ac_task]
```

## Existing organizations

A table the organization already has (`account`, a table of another solution) is declared `existing: true`. The
definition then holds only what it adds: new columns, forms and views. Build it with the organization's profile, so the
references resolve online (`xrmd solution build app.yaml --profile <org> --check`).

```yaml
# An app definition for an existing organization (X.15b): it adds a column to the standard account table, a table of its own
# that points at account and at a table of another solution, a role and an app. Build it with --profile <org>.
solution:
  name: AccountVisits
  displayName: Account Visits
  version: 1.0.0.0
  publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
choices:
  - name: ac_segment
    label: Segment
    options: [{ value: 120000, label: Small }, { value: 120001, label: Medium }, { value: 120002, label: Large }]
tables:
  - name: account
    existing: true
    columns:
      - { name: ac_segment, type: choice, choice: ac_segment, label: Segment }
    forms:
      main:
        tabs:
          - label: General
            sections:
              - label: Account
                columns: 2
                fields: [name, telephone1, ac_segment]
    views:
      - name: Acme Accounts
        columns: [name, telephone1, ac_segment]
        sort: [{ column: name }]
  - name: ac_visit
    label: Visit
    pluralLabel: Visits
    ownership: user
    primaryName: { name: ac_name, label: Name, maxLength: 200 }
    columns:
      - { name: ac_accountid, type: lookup, target: account, label: Account }
      - { name: ac_thingid, type: lookup, target: ot_thing, label: Thing }
      - { name: ac_visitdate, type: datetime, label: Visit date }
    forms:
      main:
        tabs:
          - label: General
            sections:
              - label: Details
                columns: 2
                fields: [ac_name, ac_accountid, ac_thingid, ac_visitdate, ownerid]
      quickCreate: { fields: [ac_name, ac_accountid] }
    views:
      - name: Upcoming Visits
        columns: [ac_name, ac_accountid, ac_visitdate, ownerid]
        sort: [{ column: ac_visitdate }]
roles:
  - name: Visit Planner
    privileges:
      account: { read: organization }
      ac_visit: { all: businessUnit }
app:
  name: ac_Visits
  displayName: Account Visits
  roles: [Visit Planner, Salesperson]
  navigation:
    - area: Visits
      groups:
        - group: Customers
          items: [account, ac_visit]
```

Rules:

- `existing: true` is for a table that is in the organization and that this solution did not create. A table the
  organization has, without the mark, is refused ("The table 'x' exists in the organization: mark the table 'existing:
  true'"); a marked table the organization lacks, or one this solution created, is refused too.
- An existing table takes `name`, `existing`, `columns`, `forms` and `views` only. The table keys above are refused with "An existing
  table cannot redefine '{key}'" (labels, ownership, flags and primary name are the organization's); `manyToMany` gets the
  "not supported in app definitions yet" message.
- A new column of an existing table must start with the publisher prefix. Fields and view columns may also name columns
  the organization has (`name`, `telephone1`).
- Lookups may target tables of the organization (`ot_thing` above is a table of another solution); subgrids may use
  views the organization has; an app role may name a role the organization has.
- Privileges on an existing table follow its ownership: an organization-owned table has no `assign` and `share` and only
  the `organization` depth; a business-owned table has no `user` depth and no `assign` and `share`.
- The built folder writes an existing table as a shell: empty labels (the organization's are never changed) and only the
  new columns. After the import `build --diff` reports no differences. Plain `xrmd solution diff` or `sync` of the built folder still lists
  the extended existing tables and the missing dependencies as changed. A `quickCreate`
  form of an existing table is written without enabling quick create on the table.

Compare before importing: `xrmd solution build app.yaml --profile <org> --diff` prints `+` added, `~` changed and `-`
notDefined (only in the organization; an import never deletes it), with `-o json` `added`, `changed`, `notDefined`. Exit 9
when there are differences, 0 when equal. `--diff` needs an explicit `--profile` (exit 3 without; the current profile is not used) and cannot be combined with `--check`
(exit 2). A column removed from an existing table shows as `changed <table>`.

## Real ids from `describe`

`xrmd solution describe <solution> --profile <org> --out app.yaml` writes a definition with the ids the organization has,
so building and importing it updates the forms, views and roles in place. The same ids are written by
`describe --sync` when it pulls a component. A written file looks like this (the `id:` is the first key of its component;
`ids:` is the last key of a table):

```yaml
solution:
  name: ProjectTracker
  displayName: Project Tracker
  version: 1.0.0.0
  publisher: { uniqueName: acme, displayName: Acme, prefix: ac, optionValuePrefix: 12000 }
tables:
  - name: ac_project
    label: Project
    pluralLabel: Projects
    ownership: user
    primaryName: { name: ac_name, label: Name, maxLength: 200 }
    forms:
      main:
        id: 0b1c6f4e-5d2a-4e3b-9a7c-1f2e3d4c5b6a
        tabs:
          - label: General
            sections:
              - label: Details
                fields: [ac_name, ownerid]
      quickCreate: { id: 3c2b1a09-8f7e-4d6c-b5a4-938271605f4e, fields: [ac_name] }
    views:
      - id: 7a6b5c4d-3e2f-4a1b-8c9d-0e1f2a3b4c5d
        name: All Projects
        columns: [ac_name]
        sort: [{ column: ac_name }]
    ids: { quickFind: 11111111-2222-4333-8444-555555555555, lookup: 66666666-7777-4888-9999-aaaaaaaaaaaa, associated: bbbbbbbb-cccc-4ddd-8eee-ffffffffffff }
roles:
  - id: 9e8d7c6b-5a49-4837-a615-243342516070
    name: Project Manager
    privileges:
      ac_project: { all: organization }
app:
  name: ac_ProjectTracker
  displayName: Project Tracker
  roles: [Project Manager]
  navigation:
    - area: Work
      groups:
        - group: Projects
          items: [ac_project]
```

What `describe` leaves out is listed, not guessed (see the skill, "Take over an app made elsewhere"). Facts that matter when
editing a described file:

- A table the solution holds that does not round-trip whole (typical for tables made in the web admin table designer) is
  written as `existing: true` with only its columns that do round-trip; its other columns are referenced from the
  organization. The build labels organization columns in its forms with the organization's current display names.
- `ids:` lists the generated views of the table. A generated view that the build writes differently from the
  organization's is listed as rewritten by `describe` and replaced by the next import.
- Delete an `id:` only to make a new component (it gets a derived id and the old one stays in the organization).
- `app.lock` sits next to `app.yaml`. It is written by `build --import` and `describe --sync`, never edited by hand.

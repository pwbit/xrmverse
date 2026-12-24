# Build an app with Claude Code, step by step

[← Step-by-step guides](README.md)

## Introduction

This guide builds one small application, a **Service Desk**, with Claude Code and the `xrmd` CLI, from an empty
organization to a pull request and a deployment to a test organization. For each command and each prompt it says what
it does, why it is needed and what you should see.

**The scenario.** Contoso wants tickets with a priority and a category, linked to a customer (`account`) and to the
contact who reported them, two roles (Agent and Manager) and a model-driven app called "Service Desk". Everything is
built **with Claude Code and the `xrmd` CLI only**, with no manual customization, and every change is recorded in Git.

```mermaid
flowchart LR
  subgraph PC[Your computer]
    CC[Claude Code<br/>+ xrmd plug-in]
    CLI[xrmd CLI]
    Y[app.yaml<br/>the app definition]
  end
  subgraph SRV[xrmverse server]
    DEV[organization servicedesk<br/>development]
    TEST[organization sdtest<br/>test]
  end
  GH[(Git repository<br/>contoso/servicedesk)]
  CC -- writes and edits --> Y
  CC -- runs --> CLI
  CLI -- solution build, import --> DEV
  DEV -- edit session:<br/>automatic commits --> GH
  GH -- reviewed and merged pull request --> GH
  GH -- pack, import --> TEST
```

### The rules Claude keeps

The `xrmd` skills already know these rules; the guide repeats them because every step depends on them.

| Rule | What it means in practice |
|---|---|
| The app is **only a solution** | Tables, columns, forms, views, roles, the app, workflows, plug-ins, web resources. Never a change to the platform ([Platform and applications](../../architecture.md#platform-and-applications)). |
| Components come in **only through an import** | No `xrmd table`, `xrmd apply` or MCP `apply_schema` for the app's components: everything goes through `xrmd solution build` and `xrmd solution import`. |
| A fixed deployment lifecycle | 1) create the organization, 2) import the default solution if there is one, 3) import the app's solution. No manual customization in between ([Deployment lifecycle](../../architecture.md#deployment-lifecycle-of-an-application)). |

### The steps at a glance

```mermaid
flowchart TB
  A[1. Prepare the tools] --> B[2. Create the development organization]
  B --> C[3. Connect Claude Code to the organization]
  C --> D[4. Design the data model with Claude]
  D --> E[5. Write and check app.yaml]
  E --> F[6. First import]
  F --> G[7. Bind the solution to Git]
  G --> H[8. Edit session, then pull request]
  H --> I[9. Deploy to test]
```

### Before you start

| You need | Notes |
|---|---|
| A computer with Docker | For a local development server, see [Getting started (Docker)](../administrator/getting-started.md) |
| An `xrmd` CLI and server of a release that has app definitions and Git-connected solutions | `xrmd solution build` and `xrmd solution session` must exist (`xrmd solution --help` lists them). Until such a release is published, build both from source (see [Known limits](#known-limits)) |
| A GitHub (or Azure DevOps, GitLab) repository | Step 7 |
| Claude Code | [Claude Code setup](https://docs.claude.com/en/docs/claude-code/setup) |

## 1. Prepare the tools

### 1.1 Install Claude Code

Follow the official page: <https://docs.claude.com/en/docs/claude-code/setup>. Then, in a terminal:

```bash
claude --version
```

**What you should see:** the version of Claude Code. If the command is not found, the terminal does not have the new
`PATH` yet: close it and open a new one.

### 1.2 Install the xrmd CLI

Download the archive for your platform from the **latest release**:
<https://github.com/pwbit/xrmverse/releases/latest> (`xrmd-osx-arm64.tar.gz` for Apple Silicon Macs,
`xrmd-osx-x64.tar.gz` for Intel Macs, `xrmd-linux-x64.tar.gz`, `xrmd-win-x64.zip`), check it and extract it:

```bash
shasum -a 256 -c SHA256SUMS --ignore-missing     # the archive is not corrupt
mkdir -p ~/.local/bin && tar -xzf xrmd-osx-arm64.tar.gz -C ~/.local/bin
xrmd --version
```

**Why:** Claude Code does not talk to xrmverse directly; it runs the `xrmd` CLI, as an administrator would.

If the release you have does not list `build` and `session` in `xrmd solution --help`, build the CLI and the server
image from source:

```bash
git clone https://github.com/pwbit/xrmverse.git && cd xrmverse
docker build -f docker/Dockerfile -t xrmd:local .                       # the server image
dotnet publish src/Xrmd.Cli -c Release -r osx-arm64 --self-contained -o ~/xrmd-main
export PATH=~/xrmd-main:$PATH                                           # this CLI first, in this shell
```

A CLI without a release number writes `XRMD_IMAGE=xrmd:local` at `server init`, so it uses the image you just built (see
[From a clone](../administrator/getting-started.md#from-a-clone)).

### 1.3 Install the xrmd skills in Claude Code

Start Claude Code in an empty folder and type, **inside Claude Code**:

```text
/plugin marketplace add pwbit/xrmverse
/plugin install xrmd@xrmverse
```

**What it does:** the first command registers the public repository as a plug-in marketplace; the second installs the
`xrmd` plug-in, with eight skills: `xrmd-server`, `xrmd-security`, `xrmd-schema`, `xrmd-solutions`, `xrmd-extensions`,
`xrmd-data`, `xrmd-apps` and `xrmd-migrate` (see [Skills for coding agents](../developer/agent-skills.md)).

**What you should see:** a message that the plug-in is installed; `/plugin` lists it. You **do not call the skills by
name**: Claude loads one when a request matches it ("build me a helpdesk app" loads `xrmd-apps`).

## 2. Create the development organization

This is step 1 of the deployment lifecycle. Ask Claude in plain words. **Example prompt:**

```text
Install an xrmverse server in ~/xrmd-sd with one organization called "servicedesk",
in development mode. Ask me before accepting any license terms.
```

Claude (skill `xrmd-server`) runs something like:

```bash
xrmd server init --dir ~/xrmd-sd --org servicedesk
```

**What it does:** writes `docker-compose.yml` and `.env` in `~/xrmd-sd`, generates the SQL Server password, the
development signing key and the secrets key `XRMD_SECRETS_KEY` (needed in step 7 to store the Git credential), and
creates a **CLI profile** called `servicedesk`.

**What you should see:** the question about the SQL Server license terms (default **no**). Claude **must stop and ask
you**: the skills never add `--accept-sql-server-eula` or `--accept-microsoft-license` without your yes.

Then the Microsoft SDK, again after your yes to Microsoft's terms, and the start:

```bash
xrmd sdk install --dir ~/xrmd-sd                            # asks you to accept Microsoft's terms
xrmd server up --dir ~/xrmd-sd
curl http://localhost:5001/healthz                         # -> ok
export XRMD_DEV_SIGNING_KEY=$(grep '^AUTH_DEV_SIGNING_KEY=' ~/xrmd-sd/.env | cut -d= -f2)
xrmd auth status --profile servicedesk                     # WhoAmI: who you are, in which organization
xrmd server org kind development --profile servicedesk     # mark it as a development organization
```

**Why the last command:** binding a solution to Git (step 7) is **refused in `production` organizations**; marking the
organization `development` makes clear that this is where you build.

**Step 2 of the lifecycle (default solution):** the Service Desk has none, so it is skipped. If your company had a base
solution, you would import it now, before the app.

## 3. Connect Claude Code to the organization (MCP, optional)

The skills drive the CLI. You can also give Claude the server's **MCP tools**, to read data and metadata:

```bash
claude mcp add xrmverse -- xrmd mcp --profile servicedesk
```

**What it does:** registers in Claude Code an MCP server that goes through the stdio bridge `xrmd mcp` to the
organization's `/mcp` endpoint, with the profile's token. In development mode the terminal you start `claude` from must
have `XRMD_DEV_SIGNING_KEY` exported.

**What you should see:** in Claude Code, `/mcp` shows `xrmverse` connected, with tools such as `list_tables`,
`describe_table`, `query` and `create_record` (see [MCP](../developer/mcp.md)).

> Use MCP to **read** and for **test data**. The `apply_schema` tool changes the schema directly, outside a solution: do
> not use it for the app's components. Write this rule in the project's `CLAUDE.md` too (step 4.1).

## 4. Design the data model with Claude

### 4.1 Create the repository and its `CLAUDE.md`

```bash
mkdir -p ~/src/servicedesk && cd ~/src/servicedesk && git init
```

Create a `CLAUDE.md` file in the folder (Claude Code reads it every time it starts). Suggested content:

```markdown
# Service Desk (xrmverse)
- The app is an xrmverse solution: change ONLY app.yaml and import it with `xrmd solution build`.
- Never `xrmd table`, `xrmd apply` or the MCP tool `apply_schema` for the app's components.
- Development profile: servicedesk. Publisher prefix: sd.
- Always show me the diff (`build --diff`) and wait for my yes before importing.
- Never `--overwrite`, `--yes` or license flags without my explicit yes.
```

**Why:** these are the project's rules; Claude applies them even when you do not repeat them.

### 4.2 The first prompt

Start `claude` in the folder and write:

```text
I want a model-driven app "Service Desk" for Contoso, publisher "contoso", prefix "sd".
- Ticket: title, automatic number TCK-00001, priority (Low/Normal/High), category,
  customer (account), the contact who reported it, a long description, a due date. With notes.
- Category: name only, a configuration table.
- Views: My Open Tickets, High Priority Tickets, All Tickets.
- Roles: Manager (everything), Agent (creates and edits own tickets, sees all, reads categories).
- Navigation: area Service with Tickets and Customers, area Settings with Categories.
Show me the data model first, do not write any file yet.
```

**What happens:** the `xrmd-apps` skill loads, and its first rule is "model first, and confirm it". Claude answers with
**one table** of tables, columns (with their types), lookups, roles and navigation, and **waits** for you.

**What to check in that table:**

| Check | Why |
|---|---|
| Column types only among `string`, `memo`, `int`, `decimal`, `money`, `bool`, `datetime`, `choice`, `lookup` | Other types (file, image, multi-select choice, customer) are refused by app definitions today |
| Lookups only to tables of the app or to `account`, `contact`, `systemuser`, `team`, `businessunit` | They are the only targets allowed |
| Category is **organization**-owned | Configuration tables have no owner |
| No business rules, business process flows, dashboards or scripts | They are not part of `app.yaml`: they come in a second step (step 8.3) |

Answer, for example, "OK, go ahead", or correct it ("the due date should be a date only").

## 5. Write and check app.yaml

Claude writes `app.yaml` (the skill makes it read the [app definition reference](../developer/solutions.md#build-a-solution-from-an-app-definition) first) and runs:

```bash
xrmd solution build app.yaml --check
```

**What it does:** checks the file **offline** (no organization is touched). The reader is strict: an unknown key or a
wrong type is an error with its line and column.

**What you should see when it is right:**

```text
'ServiceDesk' 1.0.0.0 is valid: 2 tables, 3 forms, 10 views, 2 roles, 1 app.
```

Ten views are the four you wrote plus, for each table, the three generated ones (quick find, lookup and associated).
**When it is wrong:** `…/app.yaml line 12, column 7: …` and exit code 2; Claude fixes that line and runs it again until
it is clean.

The complete definition of the scenario:

```yaml
solution:
  name: ServiceDesk
  displayName: Service Desk
  version: 1.0.0.0
  publisher: { uniqueName: contoso, displayName: Contoso, prefix: sd, optionValuePrefix: 14000 }
choices:
  - name: sd_priority
    label: Priority
    options: [{ value: 140000000, label: Low }, { value: 140000001, label: Normal }, { value: 140000002, label: High }]
tables:
  - name: sd_category
    label: Category
    pluralLabel: Categories
    ownership: organization
    primaryName: { name: sd_name, label: Name, maxLength: 100 }
    forms:
      main:
        tabs:
          - label: General
            sections:
              - label: Details
                fields: [sd_name]
    views:
      - name: Active Categories
        columns: [sd_name]
        filter: { statecode: active }
  - name: sd_ticket
    label: Ticket
    pluralLabel: Tickets
    ownership: user
    hasNotes: true
    primaryName: { name: sd_title, label: Title, maxLength: 200 }
    columns:
      - { name: sd_number, type: string, label: Number, maxLength: 20, autoNumberFormat: "TCK-{SEQNUM:5}" }
      - { name: sd_priority, type: choice, choice: sd_priority, label: Priority }
      - { name: sd_categoryid, type: lookup, target: sd_category, label: Category }
      - { name: sd_accountid, type: lookup, target: account, label: Customer }
      - { name: sd_contactid, type: lookup, target: contact, label: Reported by }
      - { name: sd_description, type: memo, label: Description, maxLength: 4000 }
      - { name: sd_duedate, type: datetime, label: Due date }
    forms:
      main:
        tabs:
          - label: General
            sections:
              - label: Ticket
                columns: 2
                fields: [sd_number, sd_title, sd_priority, sd_categoryid, sd_accountid, sd_contactid, sd_duedate, ownerid]
              - label: Description
                fields: [sd_description]
      quickCreate: { fields: [sd_title, sd_priority, sd_accountid] }
    views:
      - name: My Open Tickets
        columns: [sd_number, sd_title, sd_priority, sd_accountid, sd_duedate]
        filter: { statecode: active, ownerid: { eq-userid: true } }
        sort: [{ column: sd_duedate }]
      - name: High Priority Tickets
        columns: [sd_number, sd_title, sd_accountid, ownerid, sd_duedate]
        filter: { statecode: active, sd_priority: 140000002 }
        sort: [{ column: sd_duedate }]
      - name: All Tickets
        columns: [sd_number, sd_title, sd_priority, statecode, ownerid, createdon]
        sort: [{ column: createdon, descending: true }]
roles:
  - name: Service Desk Manager
    privileges:
      sd_ticket: { all: organization }
      sd_category: { all: organization }
      account: { read: organization, appendTo: organization }
      contact: { read: organization, appendTo: organization }
  - name: Service Desk Agent
    privileges:
      sd_ticket: { create: user, read: organization, write: user, append: user, appendTo: user, assign: user }
      sd_category: { read: organization, appendTo: organization }
      account: { read: organization, appendTo: organization }
      contact: { read: organization, appendTo: organization }
app:
  name: sd_ServiceDesk
  displayName: Service Desk
  roles: [Service Desk Manager, Service Desk Agent]
  navigation:
    - area: Service
      groups:
        - group: Tickets
          items: [sd_ticket]
        - group: Customers
          items: [account, contact]
    - area: Settings
      groups:
        - group: Setup
          items: [sd_category]
```

Labels are in one language (a current limit of app definitions).

## 6. First import

This is step 3 of the deployment lifecycle. **Prompt:**

```text
Build the solution and import it into the servicedesk organization. Show me the diff first.
```

Claude runs:

```bash
xrmd solution build app.yaml --profile servicedesk --diff
```

**What it does:** compares what the build would produce with what the organization already has. Read-only.

**What you should see:** the first time, every component marked `+` (added), and exit code **9**, which means "there
are differences", not an error. Claude shows you the list and **waits for your yes**. After it:

```bash
xrmd solution build app.yaml --profile servicedesk --import
```

**What it does:** in one go it builds the solution, **imports** it, **publishes** it and writes **`app.lock`** next to
`app.yaml`. `app.lock` holds the organization's id and one digest per component: next time it tells whether someone
changed something by hand in the organization (drift).

**What you should see:** a note on stderr that this is a first import and that `app.lock` was written, then the import
summary.

**Check it** (Claude suggests it on its own):

```bash
xrmd table list --custom --profile servicedesk     # sd_ticket and sd_category exist
xrmd solution list --profile servicedesk           # ServiceDesk 1.0.0.0 is installed
```

Then a **test per role**. Prompt:

```text
Smoke test the two roles with one test user each and tell me what works and what does not.
```

Claude adds a test user for each role, assigns the role and, with that user's profile, creates and reads a ticket; it
also checks that the Agent **cannot** create a category. Open `http://localhost:5001` in a browser: the **Service Desk**
app appears in the app picker only for users who hold one of its two roles.

**Commit:**

```bash
git add CLAUDE.md app.yaml app.lock && git commit -m "Service Desk 1.0.0.0"
```

## 7. Bind the solution to Git

From here on, every change to the solution goes **by itself** to a Git branch and ends in a **pull request** (see
[Git-connected solutions](../developer/solutions.md#git-connected-solutions)).

### 7.1 Prepare the repository

1. Create the repository (for example `contoso/servicedesk`) and push the commit of step 6.
2. **Protect the `main` branch** (branch protection or a ruleset). It is required: without it, starting a session is
   refused with "protect main first".
3. Create an access token for that repository only, able to write contents and pull requests and to **read the
   branch protection** (on GitHub, a fine-grained token with *Contents* and *Pull requests* read and write and
   *Administration* read). Without the last one the start is refused with "the host cannot confirm that main is
   protected". Save it in a file, for example `~/sd-token.txt`.

### 7.2 The binding

```bash
xrmd solution git bind ServiceDesk --remote https://github.com/contoso/servicedesk.git \
  --token-file ~/sd-token.txt --app-file app.yaml --profile servicedesk
rm ~/sd-token.txt
```

**What it does:** records in the organization that the solution `ServiceDesk` lives in that repository, branch `main`,
folder `src/ServiceDesk` (the default). The token is **encrypted** with `XRMD_SECRETS_KEY` and never returned. With
`--app-file app.yaml`, sessions also commit the regenerated `app.yaml` and `app.lock`.

**Why the token comes from a file:** the skills never put a secret on the command line (it would stay in the shell
history).

**What you should see:** the binding confirmed; `xrmd solution git status ServiceDesk --profile servicedesk` shows it.

### 7.3 The required check (once per repository)

```bash
xrmd solution git checks ServiceDesk --profile servicedesk
```

**What it does:** opens a pull request "xrmverse: solution checks" that adds
`.github/workflows/xrmverse-solution-checks.yml`. On every pull request the workflow packs the solution again, looks
for secrets (`xrmd solution scan`) and checks that the folder matches `app.yaml` (`xrmd solution build --verify-folder`).

**What you do:** review and merge that pull request, then make the check `xrmverse-solution-checks` **required** on the
host.

## 8. The daily cycle: session, changes, pull request

```mermaid
sequenceDiagram
  actor U as You
  participant C as Claude Code
  participant X as xrmd and the organization
  participant G as GitHub
  U->>C: "Add an SLA column and a view"
  C->>X: solution session start ServiceDesk
  X->>G: creates the branch session/<user>-<time>
  C->>C: edits app.yaml, build --check
  C->>U: shows build --diff
  U->>C: "ok"
  C->>X: build --import
  X->>G: automatic commits, secret scan first
  U->>C: "finish"
  C->>X: session finish --wait 120
  X->>G: opens the pull request (one squashed commit)
  U->>G: review and merge (xrmverse never merges)
```

### 8.1 Open the session

**Prompt:** "Open an edit session on the ServiceDesk solution."

```bash
xrmd solution describe ServiceDesk --profile servicedesk --sync app.yaml --dry-run
xrmd solution session start ServiceDesk --profile servicedesk
```

**What the first command does:** the skill starts **every** session on an existing app by checking whether someone
changed the organization in the web admin. It prints the plan and writes nothing: each component is `in step`, `pulled`,
`pushed` or a `conflict`.

**What the second does:** locks the solution **for you** (anyone else, administrators included, is refused with 409 while
the session is open) and creates the branch `session/<user>-<yyyyMMddHHmmss>` from the head of `main`.

**What you should see:** a session bar in the web admin; for other users the solution's designers turn read-only.

### 8.2 Change the app

**Prompt:**

```text
Add to the ticket an integer column "SLA (hours)" and a view "Overdue Tickets" with the active
tickets sorted by due date. Add the column to the form. Show me the diff before importing.
```

Claude edits **only `app.yaml`** (never the generated folder), then:

```bash
xrmd solution build app.yaml --check
xrmd solution build app.yaml --profile servicedesk --diff     # ~ sd_ticket, + the view, ~ the form
xrmd solution build app.yaml --profile servicedesk --import   # after your yes
```

**How to read the diff:** `+` added, `~` changed, `-` only in the organization (an import **never** deletes), `!`
**drift**: changed in the organization since the last import. With a `!` the import is refused (exit 9). Claude shows you
the `!` components and passes `--overwrite` **only** after your yes, because it overwrites changes made by hand.

**What happens by itself:** each import queues a snapshot; a background worker commits it to the session branch as you,
after scanning it for private keys, tokens and connection strings. A finding holds the commit (`held`) and pushes
nothing.

```bash
xrmd solution session status ServiceDesk --profile servicedesk
```

**What you should see:** the owner, the branch, the queued, held and failed commits and the last error.

> **Renames:** renaming a view, a role or a form that has no `id:` creates a **new** component and leaves the old one in
> the organization. Claude should tell you; delete the old one only if you agree.

### 8.3 What app.yaml does not build

Business rules, business process flows, dashboards and charts, form scripts and web resources, plug-ins, many-to-many
relationships, calculated, rollup and formula columns, file and image columns. If you ask for one, Claude should tell you
that app definitions refuse it ("not supported in app definitions yet") and take the right way, **always inside the
solution**. For example, a workflow:

```text
When a ticket is created with High priority, set its due date to today plus one day.
Do it as a workflow YAML in the ServiceDesk solution, as a dry run first.
```

```bash
xrmd workflow apply HighPriorityDue.yaml --dry-run --profile servicedesk
xrmd workflow apply HighPriorityDue.yaml --solution ServiceDesk --activate --profile servicedesk
```

**What it does:** the `xrmd-extensions` skill compiles the workflow (see
[Workflow authoring as code](../developer/workflow-authoring.md)); `--solution ServiceDesk` puts it in the solution, so it
travels with it and lands in the session's commits. Keep the workflow's YAML file in the repository too.

### 8.4 Finish the session

**Prompt:** "Finish the session and give me the link of the pull request."

```bash
xrmd solution session finish ServiceDesk --wait 120 --profile servicedesk
```

**What it does:** waits for the commit queue to drain, checks for conflicts with `main`, creates the branch
`<session branch>-pr` with **one commit** that holds the net changes and opens the pull request "ServiceDesk: edit
session by …". It also regenerates `app.yaml` and checks that it matches the exported folder. The lock is released.

**What you should see:** exit 0 with the **pull request URL**, or "no changes"; exit 2 with the conflicts or a secret
finding; exit 6 when the time is up (the finish goes on at the server: read it with `session status`).

**What you do:** review and merge on the host. **xrmverse never merges, approves or completes the pull request.**

**When the session went the wrong way:**

```bash
xrmd solution session cancel ServiceDesk --plan --profile servicedesk   # what would be restored and deleted
xrmd solution session cancel ServiceDesk --profile servicedesk          # brings the organization back to main
```

When the plan lists data loss (rows of a table or values of a column), the cancel needs an explicit
`--expect-data-loss sd_ticket=12` for each entry: Claude must show it to you and wait for your yes.

## 9. Deploy to test

The test organization uses neither a session nor `build --import`: `app.lock` belongs to the development organization,
and on another organization it is exit 2. Import what is on `main`, following the deployment lifecycle again:

```bash
xrmd server org add sdtest --dir ~/xrmd-sd                         # 1) create the organization (profile sdtest)
xrmd server org kind test --profile sdtest
# 2) default solution: none for the Service Desk
git checkout main && git pull
xrmd solution pack src/ServiceDesk --out ServiceDesk.zip           # 3) from the merged folder to a zip
xrmd solution import ServiceDesk.zip --profile sdtest
xrmd solution publish --profile sdtest
```

**What `pack` does:** builds the solution zip from the source folder in Git, which is exactly what the pull request
approved. **What you should see:** the import log; a component that cannot be honoured fails the import explicitly.

## Summary of the prompts

| Step | Prompt to Claude Code |
|---|---|
| Server | "Install an xrmverse server in ~/xrmd-sd with one organization servicedesk; ask me before accepting license terms." |
| Model | "I want a Service Desk app … Show me the data model first." |
| Build | "Build the solution and import it into servicedesk. Show me the diff first." |
| Roles | "Smoke test the two roles with one test user each." |
| Session | "Open an edit session on ServiceDesk." |
| Change | "Add the SLA column and the Overdue Tickets view. Diff before importing." |
| Logic | "A workflow YAML in the solution: High priority ticket, due date plus one day, dry run first." |
| Finish | "Finish the session and give me the link of the pull request." |
| Test | "Import the solution on main into sdtest with pack and import." |

## Known limits

- **Release.** App definitions (`xrmd solution build`, `describe`) and Git-connected solutions (`xrmd solution git`,
  `session`) need a CLI and a server image of a release that has them; the CLI 0.1.11 does not. Check with
  `xrmd solution --help`, and build from source until such a release is published (step 1.2).
- **Skills and CLI version.** `/plugin install xrmd@xrmverse` installs the skills of the repository's current source,
  which can describe commands newer than the CLI you run. Use skills that match your release.
- **Git prerequisites.** A session starts only when the bound branch is protected on the host and the credential can
  read that protection.
- **MCP `apply_schema`** changes the schema outside a solution: keep MCP for reading and test data.
- **`app.lock`** belongs to one organization: deploy to other organizations with `pack` and `import`.
- **Workflows in a session with an app file:** finishing compares the regenerated `app.yaml` with the exported folder;
  that a workflow of the solution, which `app.yaml` cannot hold, does not block the finish is not verified yet.
- **MCP in development mode** needs `XRMD_DEV_SIGNING_KEY` in the environment `claude` starts from.
- **Organizations on the xrmverse SDK** (`--sdk-free`) run no Microsoft SDK plug-ins or custom workflow activities: an
  app that brings them needs an organization on the Microsoft SDK
  ([Organizations on the xrmverse SDK](../administrator/microsoft-sdk.md#organizations-on-the-xrmverse-sdk)).
- What app definitions cannot build is listed in step 8.3; the full list is in
  [Known issues and limitations](../../known-issues.md).

## See also

- [Skills for coding agents](../developer/agent-skills.md)
- [Solutions](../developer/solutions.md): app definitions, source control, Git-connected solutions
- [MCP](../developer/mcp.md)
- [Install xrmverse, step by step](install-step-by-step.md)

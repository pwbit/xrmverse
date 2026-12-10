# Step-by-step guides

[← Manuals](../README.md)

## Introduction

The manuals describe each feature on its own page. The guides take one concrete scenario from start to finish and go
through it **command by command**: for each command or prompt they say what it does, why it is needed and what you should
see on the screen. Read a guide when you do something for the first time; go to the manuals for every option and every
limit.

```mermaid
flowchart LR
  I[Install a server<br/>administrator] --> B[Build an app<br/>with Claude Code]
  B --> M[Manuals<br/>every option and limit]
```

The examples use invented names (`contoso`, `example.com`): replace them with yours.

## Contents

**Guides**

| Page | What it covers |
|---|---|
| [Install xrmverse, step by step](install-step-by-step.md) | From an empty Linux server to the first application: Docker, DNS, the CLI, Entra ID, `xrmd server init` and `up`, checks, sign-in, users, the deployment lifecycle of an application, more organizations, backups and upgrades |
| [Build an app with Claude Code, step by step](build-an-app-with-claude-code.md) | A Service Desk app built with Claude Code and the `xrmd` skills: a development organization, the data model, `app.yaml`, build and import, role tests, Git-connected solutions, edit sessions that end in a pull request, deployment to a test organization |

## Known limits

Each guide ends with the limits that matter for its scenario; the full list is in
[Known issues and limitations](../../known-issues.md).

## See also

- [Administrator manual](../administrator/README.md)
- [Developer manual](../developer/README.md)
- [User manual](../user/README.md)

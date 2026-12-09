# User manual

[← Manuals](../README.md)

## Introduction

This manual is for the people who work every day in the apps built on xrmverse: sales people, service agents, project
managers, anybody who opens records, fills in forms and follows up activities. It explains what you see on the screen and
what to do in each situation, step by step, with a picture of the screen for every function.

The apps you use are made by your company or by a partner (see the [Developer manual](../developer/README.md)); the
pictures in this manual show **Service Desk**, an invented sample app with invented companies and people. Your app has
other tables, columns and pages, but it works the same way.

The names of buttons, fields and views are written exactly as they appear on the screen, in **bold**.

### Compared with Dataverse

If you have used Dynamics 365 or Power Apps model-driven apps, most of xrmverse will feel familiar.

| Topic | Model-driven apps in Power Apps | xrmverse |
|---|---|---|
| Choosing an app | The app list | The same idea: the **Apps** page, one card per app you may open |
| Views, forms, commands | Lists, forms and the command bar | The same layout and the same commands, with xrmverse's own look |
| Related records | A lookup opens the full page | A lookup or a subgrid row opens the record in a **side pane** beside your form; Ctrl+click (Cmd+click on a Mac) opens the full page |
| Timeline | Activities and notes | The same, plus quick filters (**All**, **Activities**, **Notes**, **Overdue**, **Mine**) |
| Looks | One look | A **classic** look and a **modern** look with boards, calendars and cards, when your administrator turns it on |
| Not available | | Business process flows, editable grids, offline use, canvas apps and custom pages |

## Contents

Start with [Getting started](#getting-started) below, which everybody needs, then read the chapters you need.

**Chapters**

| Page | What it covers |
|---|---|
| [Working with records](records.md) | Everybody: views, search, sorting, selecting rows, forms, saving, related records in side panes, assigning and sharing |
| [Activities, email and queues](activities.md) | When you follow up customers or cases: the timeline, notes and activities, writing and sending email, working items from a queue |
| [Dashboards and charts](dashboards.md) | Opening a dashboard, its charts and lists |
| [Personal settings](settings.md) | The look, colours, date and time formats, language and time zone |
| [Reference](reference.md) | Glossary, messages and what to do, keyboard |

## Getting started

### Signing in

Open the address of your organization in the browser (your administrator gives it to you, for example
`https://crm.example.com`) and sign in. Depending on how your company set xrmverse up, you sign in with your company
account (Microsoft Entra ID) or with a user name, a password and a code from an authenticator app (the server's own sign-in
page). Either way, you sign in once for every app of the organization.

### The Apps page

After signing in you see the **Apps** page: one card for each app you may open. Click a card to open the app. You can
bookmark the app's page and go straight there next time.

![The Apps page with the Service Desk app](images/app-picker.png)

| You see | What it means | What to do |
|---|---|---|
| Your app's card | You have a security role of that app | Click it |
| No card at all, and "No apps are available to you." | You have no security role of any app yet | Ask your administrator for a role of the app |
| **Tools** below the apps | You may also edit workflows | See the [Developer manual](../developer/workflow-studio.md) |

Your administrator decides who sees which app: an app is shown to the people who hold one of its security roles.

### The parts of the screen

When an app opens you see three areas.

![The Service Desk app after signing in](images/app-home.png)

| Area | Where | What it is for |
|---|---|---|
| Header | Top | The app's name, the button that collapses the navigation, your name with the **Personalization** and **Sign out** menu |
| Navigation (site map) | Left | The pages of the app, grouped in sections. When the app has several areas, a selector at the bottom switches between them |
| Main area | Centre | The page you are working on: a view (a list of records), a form (one record) or a dashboard |

The navigation shows only the pages you may open: a page of a table you cannot read is not there at all.

### Moving around

```mermaid
flowchart LR
  A[Apps page] --> H[App home]
  H --> V[A view: a list of records]
  V --> F[A form: one record]
  F -- a lookup or a subgrid row --> P[Side pane: the related record]
  P -- Save and Close, X or Escape --> F
  F -- Save and Close --> V
```

| To | Do this |
|---|---|
| Open a list | Click a page in the navigation |
| Open a record | Click its row in the list |
| Go back to the list | **Save & Close**, or the **Back** button of the view's header, or the browser's back button |
| Open a related record without leaving your form | Click the lookup's value or the subgrid's row: it opens in a side pane |
| Switch app | Go back to the Apps page (the browser's address without the app part, or a bookmark) |

Every page has its own address, so you can bookmark a view or a record, or send its link to a colleague: the link opens
the same page for anybody who may see it.

## See also

- [Working with records](records.md)
- [Administrator manual](../administrator/README.md)
- [Known issues and limitations](../../known-issues.md)

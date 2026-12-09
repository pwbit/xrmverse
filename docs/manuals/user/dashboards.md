# Dashboards and charts

[← User manual](README.md)

## Introduction

A **dashboard** puts several charts and lists on one page, so that you can see at a glance how the work is going: open
requests by status, visits of the week, the newest customers. Dashboards are made by the people who build your app; you
open them from the navigation.

### Compared with Dataverse

| Topic | Model-driven apps in Power Apps | xrmverse |
|---|---|---|
| System dashboards | Charts, lists and web content | The same |
| Charts | Drawn by Power Apps | The same chart types, drawn by xrmverse in its own style |
| Interactive dashboards, chart and view pickers | Available | Not available: the dashboard shows a notice instead |

## Opening a dashboard

Click **Dashboards** (or the dashboard's own page) in the navigation. The page shows the dashboard's name and, above it,
the **Dashboard** selector, which lists the other dashboards of the app.

![A dashboard with a chart and a list](images/dashboard.png)

| Part | What it shows | What you can do |
|---|---|---|
| Chart | The records of a view, counted or summed by a column | Rest the mouse on a bar or a slice to read its value |
| List | The records of a view | Click a row to open the record on the full page |
| Web content | A page made for your app | Depends on the page |

Each part loads on its own: if one fails (for example a view that no longer exists), it says so and the others still
show.

The numbers and lists respect your rights: you and a colleague may see different totals on the same dashboard.

## Known limits

- Interactive dashboards and the chart and view pickers are not available.
- A chart inside a form's subgrid is shown as its list, with a notice.
- More limits are in [Known issues and limitations](../../known-issues.md).

## See also

- [Working with records](records.md)
- For the people who build apps: [Dashboards and charts](../developer/model-driven-apps.md#dashboards-and-charts)

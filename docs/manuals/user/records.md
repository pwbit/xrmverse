# Working with records

[← User manual](README.md)

## Introduction

Everything you keep in an app is a **record**: a customer, a contact, a service request, a visit. Records of the same kind
form a **table**. You see the records of a table in a **view**, a list with chosen columns and a chosen order, and you
open one record in a **form**. This chapter explains both, and the commands that work on them.

### Compared with Dataverse

| Topic | Model-driven apps in Power Apps | xrmverse |
|---|---|---|
| Views, search, sort, paging | The same | The same, with xrmverse's own look |
| Personal views | **Save as new view** | The same, in the **View actions** menu |
| Commands on several records | Select rows, then the command bar | The same; the result says how many records were done and lists the failures |
| Related records | Open on the full page | Open in a side pane beside your form |
| Auto-save | Every 30 seconds | The same, when your organization keeps it on |
| Boards, calendars and cards | Not in model-driven apps | **Show as** in the modern look |

### Tasks at a glance

| Task | How | Section |
|---|---|---|
| Find a record | Type in **Search this view**, then Enter | [Searching](#searching) |
| Change the order | Click a column title | [Sorting and paging](#sorting-and-paging) |
| Keep a view of your own | **View actions**, **Save as new view** | [Your own views](#your-own-views) |
| Act on several records | Tick their rows, then a command | [Selecting rows](#selecting-rows) |
| Create a record | **New** | [Creating a record](#creating-a-record) |
| Open a related record | Click the lookup's value | [Related records](#related-records) |
| Give a record to a colleague | **Assign** | [Assigning and sharing](#assigning-and-sharing) |

## Views

Click a page of a table in the navigation: its list opens in the table's default view.

![The Service requests view](images/view.png)

| Part | What it does |
|---|---|
| Table name and view selector | The small title is the table; below it, the name of the view. Click it to choose another view of the same table: first the public views, then, after a line, your own |
| **Show as** | Only in the modern look, when the view has other modes: a board, a calendar or cards (see [Boards, calendars and cards](#boards-calendars-and-cards)) |
| Command bar | **New**, **Delete**, **Activate**, **Deactivate**, **Refresh**, **Assign** and **Share**. The commands that do not fit go into the **More commands** menu (…) |
| **View actions** | The icon at the end of the header: save, rename or delete your own views |
| **Search this view** | The search box of the table |
| Grid | The records, one per row, with a checkbox to select them |
| Paging | At the foot: the range shown ("1 - 50 of 213") with first, previous and next |

You see only the commands you may use: a command you have no right to does not appear at all. A long text is cut with
"…" and appears whole when you rest the mouse on it.

![Choosing another view](images/view-selector.png)

### Searching

Type in **Search this view** and press Enter. The search looks in the columns your app chose for searching (usually the
name and a few others). Clear the box, or press Enter on an empty box, to go back to the view.

| You type | It finds |
|---|---|
| `bright` | Records whose searched columns start with "bright" |
| `*water` | Records whose searched columns contain "water" anywhere |

![Searching the view](images/view-search.png)

When nothing matches, the grid says **No records to show**.

### Sorting and paging

Click a column title to sort by that column, and click it again to sort the other way. The list goes back to the first
page. How many rows a page holds is one of your user settings (25, 50, 75, 100 or 250; 50 by default), which your administrator can change.

### Your own views

The **View actions** menu, at the end of the header, keeps a view the way you arranged it.

| Command | What it does |
|---|---|
| **Save as new view** | Saves the current view, with your sort, as a personal view and opens it. A search is not saved |
| **Save view** | On a personal view of yours: saves the changes over it |
| **Rename view** | On a personal view of yours: changes its name |
| **Delete view** | On a personal view of yours: deletes it after asking, and opens the default view |

Your personal views are listed after the public ones in the view selector, and only you see them.

### Selecting rows

Tick the checkbox of a row to select it; the checkbox in the column title selects or clears the whole page. Clicking the
row itself (not the checkbox) still opens the record.

![Two rows selected, with the commands that act on them](images/view-selected.png)

A command that needs a selection is greyed out until you select something; rest the mouse on it to see why. Then:

| Command | When it is available | What happens |
|---|---|---|
| **Delete** | One or more rows | Asks first, then deletes them |
| **Activate**, **Deactivate** | Every selected record inactive (Activate) or active (Deactivate) | Asks for the status reason, then changes them |
| **Assign** | One or more rows | Asks for the new owner, a user or a team |
| **Share** | One or more rows | Asks with whom and with which rights |

The command runs record by record. When it ends, a message above the grid says how many were done, "{done} of {total}
done", with one line for each record that failed and why (usually a record you may not change). The selection is cleared
when you change view, search, sort or page.

### Boards, calendars and cards

In the **modern look** (see [Personal settings](settings.md)), a view can also be shown in other ways, when the app
offers them. Choose one in **Show as**.

| Mode | Shows | Useful for |
|---|---|---|
| Grid | The list | Everything |
| Board | A column for each value of a choice (for example each status), a card for each record; drag a card to another column to change the value | Following work through its stages |
| Calendar | The records on the days of a date column | Visits, deadlines |
| Cards | A card for each record, with its main values | Browsing on a narrow screen |

## Forms

Click a row to open the record in its form.

![A service request form](images/form.png)

| Part | What it does |
|---|---|
| Command bar | **New**, **Save**, **Save & Close**, **Delete**, **Activate** or **Deactivate**, **Refresh**, **Assign**, **Share**, and the commands of your app |
| Header | The record's name, whether it is saved, the table, and a few important values. The arrow next to the values opens them for editing |
| Form selector | Under the name, when the table has several forms for you: switches to another form of the same record |
| Tabs | Split a long form; click a tab title, or use the arrow keys |
| Sections and fields | Editable fields have a soft grey background; read-only fields have a thin outline and no background |
| Timeline | On many forms: the activities and notes of the record (see [Activities, email and queues](activities.md)) |

### Fields

| Kind of field | How you fill it |
|---|---|
| Text, number, money | Type the value. Numbers and amounts are shown in your format |
| Date and time | Type the date in your date format, or pick it from the calendar; type the time in your time format (see [Personal settings](settings.md)) |
| Choice | Pick a value from the list |
| Yes/No | Switch it on or off |
| Lookup (a magnifier icon) | Points to another record: type part of its name and pick it from the list, or open the search with the magnifier |

A field you may not see (a secured field) is empty for you. A field you may read but not change is read-only.

### Creating a record

**New**, in the view or on a form, opens an empty form of the same table. Fill in the fields and choose **Save**: the
record now exists, its address is in the browser and the rest of the form (subgrids, timeline) comes alive.

### Saving

| Command | What it does |
|---|---|
| **Save** | Saves your changes and keeps the form open. It is available only when something changed |
| **Save & Close** | Saves and goes back to the list you came from |
| Auto-save | When your organization keeps it on (the default), a record you changed is saved by itself 30 seconds after your last change, and when you leave the form. A new record is never saved by itself |

The foot of the form says **Unsaved changes**, **Saving...** or **Saved**. If the server refuses a change (a rule of the
app, a duplicate), the reason appears at the top of the form and your values stay, so you can correct them.

If you leave a form with changes that were not saved (and auto-save is off or failed), the app asks **Discard your
changes?**. Closing the browser tab asks through the browser's own prompt.

### Deactivating and deleting

| Command | What it does |
|---|---|
| **Deactivate** | Keeps the record but marks it inactive (for example a request that is closed). Asks for the status reason. An inactive record opens read-only |
| **Activate** | Makes an inactive record active again |
| **Delete** | Removes the record for good, after asking. Some records cannot be deleted while others depend on them |

## Related records

A record is often linked to others: a request to its customer, a customer to its contacts and requests.

| Where | What you see | What a click does |
|---|---|---|
| Lookup field | The name of the linked record, underlined | Opens it in a **side pane** |
| Subgrid | A small list of linked records inside the form | A row opens it in a side pane; **Commands** has **New** and **Add Existing** |
| **Related** tab | The other lists your app links to the record | Shows one list at a time |
| Quick view | A read-only box with values of the linked record | Nothing: it only shows |

![A customer opened in a side pane from the request's lookup](images/form-side-pane.png)

The side pane is a full form, with its own commands and its own **Save**. Close it with the **X** at the end of its
command bar, with Escape, or with **Save & Close**: your form is still there, as you left it, and its subgrids show what
you changed. Hold Ctrl (Cmd on a Mac) while you click to open the record on the full page instead.

In a subgrid, **Commands**, **New** creates a record already linked to the one you are on (for example a new visit of
this request); **Add Existing** links records that already exist.

![The visits of a request, with the subgrid's commands](images/form-subgrid.png)

A new record has no subgrids yet: they say **Save the record to see related records.**

## Assigning and sharing

Every record of most tables has an **owner**, a user or a team. The owner and your security role decide who may see and
change it.

| Command | What it does |
|---|---|
| **Assign** | Gives the record to another user or team, who becomes its owner. You may lose access to it |
| **Share** | Gives chosen people or teams access to this record only, without changing the owner |

**Share** opens a pane with two tabs.

![Sharing a record](images/share-pane.png)

| Tab | What you do |
|---|---|
| **Current shares** | See who has access and with which rights (Read, Write, Delete, Append, Append To, Assign, Share); change the ticks and choose **Save changes**, or remove a share with the bin |
| **Add users or teams** | Search users or teams by name, tick the rights (Read by default) and choose **Share** |

## Known limits

- Business process flows, editable grids, offline use, custom pages and canvas apps inside a model-driven app are not
  available.
- Sharing several records at once adds rights only; to see or remove the shares of a record, open it and use **Share**.
- More limits, with what is planned, are in [Known issues and limitations](../../known-issues.md) and, for the people who
  build the apps, in [Model-driven apps](../developer/model-driven-apps.md#known-limits).

## See also

- [Activities, email and queues](activities.md)
- [Personal settings](settings.md)
- [Reference](reference.md)

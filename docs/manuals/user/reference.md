# Reference

[← User manual](README.md)

## Introduction

This page collects what you may want to look up while you work: the words the app uses, the messages it shows and what to
do about them, and the keys that save time.

## Glossary

| Word | Meaning |
|---|---|
| **Activity** | Something done with or about a record: a task, a phone call, an appointment, an email |
| **App** | A set of pages for one kind of work (for example Service Desk), opened from the Apps page |
| **Business unit** | A part of your company; with your security role it decides which records you see |
| **Choice** | A field with a fixed list of values, such as a status |
| **Dashboard** | A page with several charts and lists |
| **Form** | The page of one record |
| **Lookup** | A field that points to another record |
| **Note** | A text, with an optional file, attached to a record |
| **Owner** | The user or team a record belongs to |
| **Queue**, **queue item** | A list of work waiting for somebody, and one piece of work in it |
| **Record** | One row of a table: one customer, one request |
| **Regarding** | The record an activity or a note is about |
| **Security role** | The set of rights your administrator gives you; it decides the apps, tables and records you see and what you may do |
| **Side pane** | A panel on the right that shows a related record without leaving your form |
| **Site map** | The navigation on the left of an app |
| **Status**, **status reason** | Whether a record is active or inactive, and why (for example Active / In progress, Inactive / Resolved) |
| **Subgrid** | A small list of related records inside a form |
| **Table** | A kind of record: accounts, contacts, requests |
| **Timeline** | The list of activities and notes of a record |
| **View** | A list of the records of a table, with chosen columns, filter and order; public views are for everybody, personal views are yours |

## Messages

| Message | What it means | What to do |
|---|---|---|
| No apps are available to you. Ask an administrator to give you a security role of an app. | You have no role of any app | Ask your administrator |
| This app does not exist or you do not have access to it. | The link points to an app you may not open, or that was removed | Go back to the Apps page |
| This record does not exist or you do not have access to it. | The record was deleted, or it is not shared with you | Ask the owner of the record, or your administrator |
| No records to show | The view, or your search, finds nothing | Clear the search, or choose another view |
| Discard your changes? | You are leaving a form with changes that were not saved | Cancel and save, or confirm to lose the changes |
| Read-only: this record's status is {state}. | The record is inactive | **Activate** it if you need to change it |
| Save the record to see related records. | A new record has no related records yet | Save it first |
| Save the record to see its timeline. | The same, for the timeline | Save it first |
| The requested form is not available. The default form opened instead. | The link named a form you may not use | Nothing: you are on the form you may use |
| No form of this table is available in this app. | The app gives you no form of this table | Ask the people who build the app |
| This app has no dashboards. | The app has no dashboard yet | Nothing |
| Chart and view pickers are not available in this version | The dashboard was made with options xrmverse does not offer | Nothing: the rest of the dashboard works |
| Pages of type "{pageType}" are not available in this version. | The app links to a kind of page xrmverse does not offer | Tell the people who build the app |
| {code}: {message} at the top of a form | The server refused the save (a rule of the app, a duplicate) | Read the message, correct the values and save again |

## Keyboard

| Where | Key | What it does |
|---|---|---|
| View | Enter in **Search this view** | Runs the search |
| View | Enter on a row's name | Opens the record |
| Form | Arrow keys, Home, End on the tabs | Move between tabs |
| Form | Ctrl+click (Cmd+click on a Mac) on a lookup or a subgrid row | Opens the record on the full page instead of a side pane |
| Side pane | Escape | Closes the pane |
| Timeline | Up, Down | Move between items |
| Timeline | Enter | Opens an activity, or shows a note's text |
| Timeline | Space | Expands or collapses the item |
| Timeline | N | Opens a new note |

## See also

- [Getting started](README.md#getting-started)
- [Known issues and limitations](../../known-issues.md)

# Activities, email and queues

[← User manual](README.md)

## Introduction

**Activities** are the things you do with a customer or about a record: a phone call, a task, an appointment, an email.
**Notes** are what you write down, with a file if you need one. Both are attached to a record (its **Regarding**), and the
record's **timeline** lists them. **Queues** hold work that waits for somebody to take it, such as the emails that arrive
at a support address.

### Compared with Dataverse

| Topic | Model-driven apps in Power Apps | xrmverse |
|---|---|---|
| Timeline | Activities, notes and posts, with filters | The same, plus quick filters (**All**, **Activities**, **Notes**, **Overdue**, **Mine**) and keyboard shortcuts |
| Email | Write, send, attachments | The same; an attachment can be previewed (PDF files, images and plain text) |
| Queues | Add to queue, Pick, Release, Route, Remove | The same commands |

### Tasks at a glance

| Task | How | Section |
|---|---|---|
| See what happened with a customer | The timeline of the customer's form | [The timeline](#the-timeline) |
| Write a note | **Take a note...** in the timeline | [Notes](#notes) |
| Plan a call or a task | **+** in the timeline | [Activities](#activities) |
| Close a task | **Complete** on the task in the timeline | [Activities](#activities) |
| Send an email | A new email, **Send** | [Email](#email) |
| Take work from a queue | **Pick** on the queue's items | [Queues](#queues) |

## The timeline

Many forms show the timeline of the record, usually on the right or in a tab of its own.

![The timeline of a customer](images/timeline.png)

| Part | What it does |
|---|---|
| **Search timeline** | Finds activities and notes by their title and text |
| Quick filters | **All**, **Activities**, **Notes**, **Overdue** and **Mine**, each with how many items it shows |
| **Filter** | More filters: kind of activity, status (Active, Overdue, Closed), status reason, due date, modified date, owner |
| **+** | Creates a note or an activity for this record |
| **More options** | **Newest first** or **Oldest first**, **Expand all** or collapse all, **Refresh** |
| Items | One line per activity or note, with a short preview of its text; click it to expand it and read the text. An expanded email shows its formatting |
| **Load more** | The timeline shows 10 items at a time |

You see only the activities and notes you may read. The timeline updates after a change you make in it; for a change made
somewhere else (another person, another tab), choose **Refresh** in **More options**.

### Notes

Click **Take a note...** under the search box, give it a **Title** and a **Note text**, attach a file if you want, and
save. You can also drop a file on the timeline: the note opens with that file attached. A file larger than your
organization's limit is refused before it is sent.

On a note in the timeline: **Edit**, **Download attachment** and **Delete**, when you may.

### Activities

**+** lists **Note** first, then the kinds of activity you may create (for example **Task**, **Phone Call**,
**Appointment**, **Email**). The activity's form opens with **Regarding** already set to the record; after you save it,
the app comes back to the record.

On an activity in the timeline:

| Action | What it does |
|---|---|
| **Open** | Opens the activity's form |
| **Complete** | Closes the activity as completed in one click (not for an email: an email is completed by sending it) |
| **Assign** | Gives the activity to another user or team |
| **Delete** | Deletes it, after asking |

An activity past its due date shows **Overdue** with the number of days.

## Email

An email is an activity too. Open a new one from the timeline (**+**, **Email**) or from the **Emails** page of your
app, if it has one.

![Writing an email](images/email-form.png)

| Field or command | What it does |
|---|---|
| **From** | You, or a queue you may send from (for example a support address); your organization may allow queues only |
| **To**, **Cc**, **Bcc** | Type a name or an address: a matching contact, account or user becomes a chip; an address that matches nobody stays as a dashed chip marked unresolved. Paste a list separated by `;` or `,` |
| **Subject**, body | The message. The body has a toolbar: bold, italic, underline, size, color, lists, indent, alignment, link, **Clear formatting** and **HTML source** |
| **Attachments** | Drop files on the box or **browse**; **Preview** shows PDF files, images and plain text, **Download** saves the file, **Delete** removes it. The box appears once the email is saved |
| **Send** | Saves the email and sends it. If some recipients are unresolved and your organization does not send to plain addresses, the app tells you which ones |

After **Send** the email shows **Pending Send** until the server has sent it, then **Sent** (with the time) or
**Failed** (with the reason). A sent email opens read-only.

### Reading an email

A received or sent email shows with its formatting, pictures and links. Pictures that would be downloaded from the
internet are not loaded, because that can tell the sender you opened the message: choose **Show images** to load them.
Links open in a new tab.

## Queues

A queue is a list of work waiting for somebody: emails received at a support address, cases to look at. Each piece of
work in a queue is a **queue item**. Your app shows the queues you are a member of, and the public ones.

![The items of a queue, with the queue commands](../../images/queue-item-grid.png)

| Command | Where | What it does |
|---|---|---|
| **Add to queue** | The list of a table that uses queues | Puts the selected records in a queue you choose |
| **Pick** | The queue items | You become the worker of the item: the others see that you are working on it |
| **Release** | The queue items | Gives the item back to the queue, with no worker |
| **Route** | The queue items | Moves the item to another queue (for example an escalation queue) |
| **Remove from queue** | The queue items | Takes the item out of the queue (the record itself stays) |

```mermaid
flowchart LR
  N[New email or record] -- Add to queue --> W[Waiting in the queue]
  W -- Pick --> M[You work on it]
  M -- Release --> W
  M -- Route --> O[Another queue]
  M -- Remove from queue --> D[Done]
```

## Known limits

- Posts appear in the timeline only when your app turns them on.
- While you edit a message, pictures embedded from attachments and pictures from the internet are not shown; they are
  kept in the message.
- An attachment of a type your organization blocks (for example a program) cannot be added; an HTML, SVG or XML file is
  never previewed, only downloaded.
- More limits are in [Known issues and limitations](../../known-issues.md).

## See also

- [Working with records](records.md)
- [Reference](reference.md)
- For administrators: [Email and queues](../administrator/email-and-queues.md)

# Audit write golden dumps (S.2f1)

What `tests/Xrmd.Integration.Tests/AuditWriteProbeTests.cs` saw of the audit writes, of what the audit messages answer
for them, and of the change data codec: the `audit` rows of Create, Update, Delete, Assign and SetState, of Associate and
Disassociate, of the share messages and of the role privilege messages, `RetrieveAuditDetails`,
`RetrieveRecordChangeHistory` and `RetrieveAttributeChangeHistory` through the service and the Web API, and
`ChangeData.Serialize`, `ChangeData.Deserialize` and `AuditFieldSecurity.WithoutColumns` on stored text. They were
captured on the code before the change records, `ChangeData`, `AuditPolicy` and `AuditWriter` move from the Dataverse SDK
types onto the server's model (plan S.2f1, Task 1; items 1 to 5 of the plan's Review Focus). Later tasks keep these files
byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is written once
and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this
directory.

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with one table, made
once if missing and never deleted:

- `new_f1audited`: user-owned, auditing on, primary name `new_name`. One audited column per type of Review Focus 1:
  `new_text` (String, 100), `new_memo` (Memo, 10,000), `new_whole` (Integer), `new_big` (BigInt), `new_decimal`
  (Decimal, precision 10), `new_float` (Double, precision 5), `new_money` (Currency, precision 2; its `new_money_base`,
  `transactioncurrencyid` and `exchangerate` come with it), `new_flag` (Two options), `new_local` (date and time, user
  local), `new_dateonly` (date only), `new_tzi` (date and time, time zone independent), `new_choice` (Choice),
  `new_choices` (Choices), the lookup `new_accountid` to `account` and the Customer `new_customerid` (account or
  contact). Also `new_quiet` (String, auditing off), `new_secret` (String, audited and secured: no field security
  profile grants it), the file `new_doc`, the image `new_pic`, and the N:N `new_f1audited_account` with `account`.

The organization's auditing is switched on for each test and set back to what it was in a `finally`. Fixed ids are
`d0d0d0d0-0000-4000-8000-0000000f1{n:D3}`, one hundred per test: attribute changes 1xx, events 2xx, reads 3xx, and the
codec's stored text 4xx (never written to the database). Each test deletes the rows of its hundred at its start and
at its end. Users, teams and roles are made per run in the root business unit with fixed names (`f1 assignee`, `f1 share
user`, …), since a lookup stores the name of its target. At the end of each test they are removed in SQL with every
audit row of them, their role assignments, shares and privileges, and the `grant-` roles that gave them their privileges.

**Every case starts from a known state.** Before a case, the rows of its ids are deleted (the `new_f1audited` rows,
accounts and contacts through the service, their N:N rows and shares in SQL) with every audit row of them. Then the case
arranges the records it needs, the audit rows the arrangement wrote are deleted, and the case runs its one call. A case
lists only the audit rows that call wrote. Some cases are chained: they arrange nothing and start from the end state of
the case before them, which itself started from a reset. These are `update`, `assign`, `setstate` and `delete account`
after `create account`; `webapi update f1` after `webapi create f1`; the N:N cases after the first associate; the role
assignment cases one after another on the same user, team and role. Each chain is the same on every run.

**The order of the history in `reads.txt`.** After each write of the arrangement, the audit row it wrote is given its
own `createdon` in SQL, one second after the previous write's (starting an hour before the test, inside the
retention). So the history's newest-first order, the names `{a:audit n}` and the two pages do not depend on the clock's
resolution.

### Normalisation

Ids are written by role (`kit.Name`: `{a:create row}`, `{a:assignee}`, `{user}` for the administrator, `{businessunit}`
for the root business unit, `{a:base currency}`, each privilege of the table by its name). In `reads.txt` the audit rows
are named `{a:audit n}` and their transactions `{a:transaction n}`, oldest first, and `createdon` (with its formatted
value) is taken out of every audit record. No run id, timestamp or row version reaches a file. The values the cases
write are fixed dates before 2024, which stay as they are, with their formatted values. Web API dates from 2024 on would
be `{date}` and etags `{etag}`; the files hold none.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `changedata.txt` | `Attribute_changes_are_todays` | Review Focus 1 and 2. Per case `{case}: rows {n}`, then each audit row the call wrote: `action`, `operation`, `objecttypecode`, `objectid`, `userid` and `callinguserid` by role, and `changedata` as stored. |
| `events.txt` | `Event_changes_are_todays` | Review Focus 3. The same lines for Associate and Disassociate, role assignments, the share messages and the role privilege messages, with the fault when a call was refused. |
| `reads.txt` | `Audit_reads_are_todays` | Review Focus 4. The audit answers of one row's history (`CoreDump.ValueText`, attributes and formatted values by name, each value with its CLR type), then the reader without the `new_secret` profile, then the Web API JSON as returned. |
| `codec.txt` | `Change_data_codec_is_todays` | Review Focus 5. Per stored text: the text, `Serialize(Deserialize(text))` or the exception type and message, then `WithoutColumns(text, {new_text})` and `WithoutColumns(text, {new_secret})` (`null` when it hides everything). No CLR type of a decoded value is written here: those change by design in Task 2, and `reads.txt` pins what readers see. |

### What each case changes

`changedata.txt`, in order:

- **create f1 every value**: a Create of `new_f1audited` with every column of Review Focus 1 (a big integer above `int`,
  a decimal at full scale, the dates in each behaviour, choices in the order C, A, a lookup and a customer given with
  another name than their target's). The row holds every audited value with a value, the generated ones too (`ownerid`,
  `statecode`, `statuscode`, `transactioncurrencyid`, `exchangerate`), and not `new_quiet`.
- **update f1 every value**: each audited column to another value (a small big integer, a negative decimal of 10
  places, a `Local` kind date, another lookup, a customer that becomes an account).
- **update f1 every value cleared**: each column to null; the new values are JSON null.
- **update f1 memo of 5000 / of 5001 / cut inside a surrogate pair**: a text kept as it is, cut to 5,000 and ended with
  `…`, and cut before a surrogate pair whose high half is the 5,000th character.
- **delete f1 every value**: the old values of the full row.
- **assign f1**, **setstate f1**: their own actions (13 and 41), the owner and the state only.
- **update f1 statecode and statuscode**: the same state change through Update is an Update (2).
- **update f1 by an impersonating caller**: `userid` is the impersonated user, `callinguserid` the administrator.
- **create / update / assign / setstate / delete account**: the same on a seeded table, with its own audited columns.
- **update f1 with the stored values**, **lookup by the same id with another name**, **choices in another order**,
  **currency 1.0 against 1.00**, **unaudited column only**, **image column only**, **upload f1 file column only**,
  **with the organization's / the table's auditing off**: no row.
- **update f1 with the column's auditing off**: only the other column (`new_whole`) is in the row.
- **webapi create f1**, **webapi update f1**: the Web API control of Decision 6, the values of the first two cases (the
  customer bound as `new_customerid_contact@odata.bind`, then `new_customerid_account@odata.bind`).

`events.txt`: Associate and Disassociate on `new_f1audited_account` from the row and from the account, again on a pair
that is (not) associated; a role assigned to and removed from a user and a team, from the principal and from the role;
GrantAccess, ModifyAccess and RevokeAccess to a user and a team with combined masks, with and without an earlier share,
and a grant of the rights the user already has; AddPrivilegesRole at each depth, at three depths at once, at another
depth, and of a privilege the role has; ReplacePrivilegesRole with other privileges and with the same; RemovePrivilegeRole
of a privilege the role has and of one it lacks. Every reference the caller passes carries a `Name`.

`reads.txt`: one `new_f1audited` row created, updated, assigned, set inactive, associated, shared and unshared; a role
given a privilege; a second row created and deleted; a third row created and updated with a column `new_f1gone` that is
then deleted. Then `RetrieveAuditDetails` of each of the twelve rows, `RetrieveRecordChangeHistory` of the first row in
two pages of four (cookie and total count), `RetrieveAttributeChangeHistory` of `new_big` and `new_choices`, the history
of the deleted row and of the row of the deleted column (its name in `DeletedAttributes`). The reader (read on the table
and the two audit read privileges, no profile for `new_secret`) reads the history, one detail and `audit` with
`RetrieveMultiple` (`changedata`); the administrator reads `audit` the same way. Last, the Web API:
`GET audits({id})/Microsoft.Dynamics.CRM.RetrieveAuditDetails` of two rows, `GET RetrieveRecordChangeHistory(Target=@t)`
as the administrator and as the reader, `GET RetrieveAttributeChangeHistory(Target=@t,AttributeLogicalName=@a)` of
`new_big` and `new_choices`, and `GET audits?$select=changedata&$filter=…` as both.

`codec.txt`: each kind as today's writer stores it (create, update, delete, an update of `new_secret` only, no values,
relationship, share, role privileges), then stored text written another way (members out of order, escapes, a lookup
or relationship target with no `name` member, a share principal with a name, a text of 5,001 characters, an extra
member, a column twice, whole numbers at and past the limits, numbers in exponent form, money with spaces or a thousands
separator, a date without milliseconds, a privilege depth of 9 and -1, a mask with unknown bits), then malformed and
foreign text (not JSON, an array, no version, versions 2, 0, `1.0` and `"1"`, an unknown or non-string kind, an unknown
tag, an extra member in a tag, an empty tag, a fraction, an array value, a string or number of the wrong JSON type, an id
that is not a guid, a missing member of each kind).

## Step 1 (checked before the probes)

- **The values of an audit image.** The core's audit image (`CoreOperations.RetrieveRecordAsync` with the audited
  columns, as `AuditImageAsync` reads it) and the SDK image the bridge writes out (`ToSdk` of it) hold, for every audited
  column of `new_f1audited` and `account`: `string`, `int`, `long` (`new_big`, small values too), `decimal` (`new_decimal`,
  `exchangerate`), `double`, `bool`, `DateTime` of kind `Utc` (all three behaviours), `ChoiceValue` / `OptionSetValue`
  (`new_choice`, `statecode`, `statuscode`), `ChoiceValues` / `OptionSetValueCollection`, `MoneyValue` / `Money`, and
  `RecordReference` / `EntityReference` with the target's name (`ownerid`, `transactioncurrencyid`, the lookup, the
  customer). Every one is a type Decision 2 lists. `new_quiet`, the file and image columns, `new_money_base` and the
  lookup name companions are not audited columns, so they are never read. `account` on this server has no money, whole
  number or Boolean column; its audited columns are text, lookups, `exchangerate`, the state and the owner (and
  `overriddencreatedon`, which no case sets).
- **The role privilege grants.** `SecurityAdministration.RoleGrantsAsync` maps each stored depth mask to its widest depth
  through `Scope`, which gives only `Basic`, `Local`, `Deep` or `Global`, and leaves out a row without a depth. So the
  bridge's `ToSdk` of a grant never meets an undefined depth.
- **The refusal of `ChangeData.Serialize`.** No image value reaches it: the types above all have a format, and a file
  or image column (whose value would be `byte[]`) is never an audited column. The unit test's `byte[]` stays the only case.
- **Each case makes a real change.** Every case of `changedata.txt` and `events.txt` that writes a row is a change on
  today's code; every case with `rows 0` is one the no-change rules (or a switch) cover, and the column switch case writes
  the row of the other column.

## What today's code shows (recorded as it is)

- **The two entries agree.** The Web API create and update store the same change data as the service's create and update
  of the same values (Decision 6: the audit images are read from the database by the core).
- **References.** A lookup stores the name of its target as read from the database, never the name the caller gave. The
  targets of a relationship change and the principal of a share are stored with `"name":null`, whatever the caller's
  reference carried.
- **Text and numbers.** Text is cut to 5,000 characters plus `…` (written `…`), one character shorter when the
  5,000th is the high half of a surrogate pair. Non-ASCII characters and `"` are written as `\uXXXX` escapes. Money is
  written at the column's stored scale (`12.3400`), decimals at the column's (`1.0000000000`), a big integer as a JSON
  number whatever its size.
- **Readers.** A small big integer is read back as `Int64`. `OptionSetValueCollection`, `Money` and `EntityReference`
  with the stored name come back with formatted values in en-US. `RolePrivilege` values read back with `PrivilegeName`
  `""`. The deleted column is listed in `DeletedAttributes` of both rows that hold it and is absent from their images. The
  reader without the `new_secret` profile gets every answer, and every `changedata`, without `new_secret`.
- **The Web API `audit` entity has no `changedata`.** `GET audits?$select=changedata` is a 400 "Could not find a property
  named 'changedata' on type 'Microsoft.Dynamics.CRM.audit'.", as `docs/auditing.md` documents.
- **No-change rules.** Associating a pair that is already associated is a 412 "Cannot insert duplicate key." and writes
  nothing. Disassociating a pair that is not associated, revoking from a principal without a share, granting rights the
  principal already has, adding a privilege the role has at the same depth, replacing privileges with the same ones and
  removing a privilege the role lacks each write no row. ModifyAccess without a share writes a ModifyShare row (48) from
  `0`. Uploading a file is not an audited change.
- **Codec.** Text written another way is read and written back in today's form (members sorted, escapes, invariant
  numbers, `"name":null` added). `WithoutColumns` returns the stored text unchanged when it holds none of the hidden
  columns, and re-serialises it otherwise. Malformed text is a `FormatException` (`WithoutColumns`: `null`, which hides
  it all); some texts come from .NET rather than the codec (an id that is not a guid, a date without milliseconds, a
  decimal in exponent form). Two messages do not describe their case: an empty tag object says "has more than one
  member", and a whole number above a `long` says "which is not a whole number". A privilege depth of 9 or -1 and a mask
  with unknown bits are read back as they are.

## Differences found (Decision 6)

- **The order of the grants in a role privilege change follows the database engine.** `RoleGrantsAsync` orders the
  grants by privilege id in SQL (`ORDER BY rp.privilegeid`), and SQL Server sorts `uniqueidentifier` values in another
  order than PostgreSQL sorts `uuid` values. The same change stores its `old` and `new` lists in a different order on the
  two engines, and the `RolePrivilegeAuditDetail` lists them in that order. This is between the two engines of xrmverse,
  not a difference from Dataverse that a client of one organization sees. The role privilege cases of `events.txt` and
  `reads.txt` use privileges that both engines sort alike (Read, Append, Delete; Read, AppendTo, Create), so the files
  are the same on both engines.
- No other difference from Dataverse was found that `docs/known-issues.md` or `docs/auditing.md` does not already list.

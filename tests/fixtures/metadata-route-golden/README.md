# Metadata route golden dumps (S.2f6d2)

What `tests/Xrmd.Integration.Tests/WebApiMetadataRouteProbeTests.cs` saw of the Web API routes of `MetadataController`
(`EntityDefinitions`, `EntityDefinitions(…)/Attributes`, `EntityDefinitions(…)/Keys`, `GlobalOptionSetDefinitions`,
`RelationshipDefinitions`, `CreateCustomerRelationships` and their writes): what each read answers, how each write route reads its
body and its URL key, and what the two creates (`POST EntityDefinitions`, `POST …/Attributes`) check and leave in the rows. They were
captured on the code before the controller moves onto the model (plan S.2f6d2). The port keeps these files byte-identical. The same
write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and an existing
file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

The bodies of `bodies.txt` come from `tests/Xrmd.WebApi.Tests/MetadataRoutesAsBefore.cs` (`FocusBodies`), a copy of today's body
reader kept for the twin tests of the model reader.

## Arrangement

Every test runs on an organization database of its own (`CoreScenarioKit.StartAsync(fx, ownDatabase: true)`): metadata writes
reload the metadata cache of the organization they run on, and object type codes are given in order on a fresh database. No test
imports a solution. Each test makes, with fixed ids or fixed names:

- the test publishers (`TestPublishers.EnsureAsync`) and the kept table `new_f6d2base`, user-owned, with the primary column
  `new_name` (`CreateEntity`);
- the standard components (`World.StandardAsync`): the table `new_f6d2other`; the global choice `new_f6d2choice` (options
  `100000000` "One" and `100000001` "Two"); on `new_f6d2base` the String column `new_f6d2text`, the Memo column `new_f6d2memo`, the
  Picklist `new_f6d2pick` and the MultiSelectPicklist `new_f6d2multi` (local options 1 and 2), the Boolean `new_f6d2flag`, the
  Picklist `new_f6d2gpick` on the global choice, the Image column `new_f6d2image`; the lookup `new_f6d2lookupid` with the one-to-many
  `new_f6d2other_new_f6d2base` (`CreateOneToMany`);
- the components the cases make and remove: the tables `new_f6d2made` and `new_f6d2madetwo`, the columns `new_f6d2gone` and
  `new_f6d2col`; `Reads_are_todays` also makes the elastic table `new_f6d2elastic`;
- the unmanaged solution `f6d2solution` under the publisher `testpublisherpb` (`TestPublishers.All`), with a fixed id;
- for the managed layer cases of `creates.txt`, a `Managed` layer (`LayerKind.Managed`) of the probe's own on `new_f6d2other`,
  written through the `ComponentLayerStore`, owned by a solution id named `managed layer owner`; its XML
  (`<ImportExportXml><entity>…`) holds no flag or sets `CanCreateAttributes` to 0; the probe runs no import;
- the callers: the fixture's administrator; users made in SQL with fixed ids and object ids, each with a role of its own
  (`WebApiRelationProbeTests.UserAsync`, `RoleAsync`), `f6d2 customizer` and `f6d2 reader` (the privileges each role holds are those
  of `WebApiMetadataWriteProbeTests`, named in the test source); and the non-member of `WebApiRecordProbeTests` (an Entra object id no
  `systemuser` holds).

Fixed ids are `d0d0d0d0-0000-4000-8000-0000f6d2{n:D4}` (the `f6d2` range, used by no earlier probe): `Reads_are_todays` 0000 to
0999, `Bodies_are_todays` 1000 to 1999, `Creates_are_todays` 2000 to 2999. A test that runs past its range fails.

**Cleanup.** The database is the test's own and goes with the kit. In `creates.txt` each success is followed by its rows, then the
world is put back (`World.ResetAsync`): the probe's managed layers and the `Active` rows of the probe's components removed (in SQL),
then as the administrator, by name and when they exist, `new_f6d2gone`, `new_f6d2made` and `new_f6d2col` as columns, the tables
`new_f6d2made` and `new_f6d2madetwo`, and the standard components made again where missing. In `bodies.txt` the deletes by
`MetadataId` remake, before each caller, the table `new_f6d2made`, the column `new_f6d2gone` and the one-to-many they remove.

### Normalisation

The text is normalised as `WebApiFileProbeTests.Normalize` does it. Ids are written by role (`kit.Name`): `{a:table new_f6d2base}`,
`{a:column new_f6d2base.new_f6d2memo}`, `{a:choice new_f6d2choice}`, `{a:an id no component has}`, `{a:managed layer owner}`, the
callers (`{a:f6d2 customizer}`, `{a:non-member object id}`…) by what they are; every other id numbered `{idN}` in first-seen order.
Solution rows print the solution's unique name (`Default`, `Active`, `f6d2solution`), not its id. The base URL is `{base}`. The
object type codes given to custom tables (`"ObjectTypeCode"` of 10000 and above) are numbered `{otcN}` in first-seen order within
each text they are normalised in.

Each case is written as `--- label`, then the request once (`> METHOD path`, the `MSCRM.SolutionUniqueName` header when sent, the
content type and the body when there is one), then the answer of each caller: `<< as …`, the status (`< 204 NoContent`), the headers
the route sets among `OData-Version`, `Content-Type`, `Location`, `OData-EntityId` and `Preference-Applied`, then the body. An answer
equal to an earlier caller's is written `<< as …: the answer of …`. A case pinned by another golden directory is one line,
`--- label: pinned … by …`, with no request.

An unfiltered list (`EntityDefinitions`, `GlobalOptionSetDefinitions`, `RelationshipDefinitions`, without `$filter`) is written as
its `@odata.context`, the number of its entries, the SHA-256 of the normalised list in upper-case hexadecimal and, one per line
(`< entry`), the normalised entries of the probe's own components (a name that starts with `new_f6d2`).

A rows dump (`  rows:`) lists each `meta.entity`, `meta.attribute`, `meta.relationship` and `meta.optionset` row of the probe's
components (a name that starts with `new_f6d2`) by key, with its stored definition when new or changed since the last dump,
`unchanged` otherwise, `removed` when gone; then the `solutioncomponent` rows of the probe's components and of `f6d2solution`
(solution, `componenttype`, `rootcomponentbehavior`) and the layers of the probe's components and of the managed layer owner.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `reads.txt` | `Reads_are_todays` | The reads, as the administrator and as `f6d2 reader`. Sections `EntityDefinitions`, `Keys`, `Attributes`, `$expand=OptionSet,GlobalOptionSet`, `GlobalOptionSetDefinitions`, `RelationshipDefinitions`, `kept empty settings`. |
| `bodies.txt` | `Bodies_are_todays` | Each body on each write route that reads it, and the URL keys of the write routes, as the four callers. Sections `before the cases`, `EntityMetadata`, `AttributeMetadata`, `LookupAttributeMetadata`, `RelationshipMetadataBase`, `OptionSetMetadataBase`, `CreateCustomerRelationships`, `URL keys`, `updates by MetadataId`, `updates with a server-owned setting`, `deletes by MetadataId`, `after the cases`. |
| `creates.txt` | `Creates_are_todays` | The checks of the two creates, without the header, with `MSCRM.SolutionUniqueName: f6d2solution` and with `f6d2nosuch`, as the four callers; after each success the rows. Sections `before the cases`, one per header, `after the cases`. |

### What each case reads

`reads.txt`:

- **EntityDefinitions**: the list; `$select` of every name the route accepts (the 119 public instance properties of
  `EntityMetadata`), an unknown name, a name in another casing and `Attributes`; `$filter=LogicalName eq '…'`, with a quote doubled,
  with spaces around, on another property; `$expand=Attributes` with and without its own `$select`, and with `$select` of every name;
  `$expand` of something else; a table by name, by name with `$expand=Attributes`, by `MetadataId` (bare and in braces), with
  `$select` of every name; `account` with `$select`; the elastic table; a name in another casing.
- **Keys**: of a standard table, of the elastic table with `$select`, of an unknown table.
- **Attributes**: the columns of `new_f6d2base` with `$select` and with an unknown name in it; one column of each SDK class of
  `new_f6d2base` and of `account`, and each column of the probe, by name, by `MetadataId` with `$select`, and cast to its own class,
  to `AttributeMetadata`, to `EnumAttributeMetadata`, to a sibling class, to an unknown class, to its own class in lower case and
  without its namespace. This separates the column classes the cast check accepts for each stored class.
- **$expand=OptionSet,GlobalOptionSet**: `OptionSet`, `GlobalOptionSet` and both on the local and global Picklists, the Boolean, the
  MultiSelectPicklist, `statecode` and `statuscode`, and on the String column; with the cast; `$expand=Attributes` on a column.
- **GlobalOptionSetDefinitions** and **RelationshipDefinitions**: the list, the list with `$select`, one by name, one by `MetadataId`
  with `$select`, a name with a quote doubled.
- **kept empty settings**: after empty `AttributeType` and `AttributeTypeName` are kept on `new_f6d2text` and empty
  `IsValidForCreate` and `IsValidForUpdate` on `new_f6d2image` (unmodelled XML, as an import keeps it), the table with
  `$expand=Attributes`, with `$select` and `$expand=Attributes($select=…)`, the list with `$filter`, `$select` and
  `$expand=Attributes`, each of the two columns by name and with `$select`, and the column list with `$select`.

`bodies.txt`, each case as the administrator, `f6d2 customizer`, `f6d2 reader` and the non-member. The bodies are named after kept
components, so a body the route reads in meets a component that exists (412), or, on a `PUT`, names another component than the URL
(400), or meets another 400 of the route before any write; nothing is written. Per root type, the bodies separate how the reader takes `@odata.type`: with and without `#`, first or last,
the root's own name, a base name (`AttributeMetadata`, `OptionMetadata`, `OptionSetMetadataBase`, `RelationshipMetadataBase`), an
abstract class (`EnumAttributeMetadata`), a type of another root, an unknown name, the name in lower case, without its namespace, in
the SDK's namespace, empty, `#` alone, a number, null, an object and twice; then a property the type does not have, a property
without a public setter, a server-owned property, a property of another kind, a value of the wrong JSON kind for each kind of member
(string, Boolean, number, label, localized labels, managed property, required level, enum, collection, nested typed object), a key
given twice, and bodies that are no JSON object (empty, null, an array, a number, a string, `true`, a literal that is no JSON, an
object cut short).

- **EntityMetadata**: on `POST EntityDefinitions` and `PUT EntityDefinitions(LogicalName='new_f6d2other')`.
- **AttributeMetadata**: on `POST EntityDefinitions(LogicalName='new_f6d2base')/Attributes` and
  `PUT …/Attributes(LogicalName='new_f6d2memo')`: three bodies of each public SDK column class (`@odata.type` with `#` first, without
  `#` first, with `#` last) and the cases above, with options typed, untyped and wrong for the choice classes and `Targets` for the
  lookup.
- **LookupAttributeMetadata**: as the `Lookup` of a one-to-many (`POST RelationshipDefinitions`) and of `CreateCustomerRelationships`.
- **RelationshipMetadataBase**: on `POST RelationshipDefinitions`, one-to-many and many-to-many (a many-to-many with a lookup or
  without `IntersectEntityName`), the one-to-many's lookup null, a string, another column type, untyped, typed unknown and typed
  `ComplexLookupAttributeMetadata`; `CascadeConfiguration` and
  `AssociatedMenuConfiguration` of the wrong kind.
- **OptionSetMetadataBase**: on `POST GlobalOptionSetDefinitions`, `OptionSetMetadata` and `BooleanOptionSetMetadata`, options typed
  `OptionMetadata`, `StatusOptionMetadata`, `StateOptionMetadata` and unknown, option values of the wrong kind.
- **CreateCustomerRelationships**: the parameters in another order, in another casing, unknown, an annotation, `Lookup` given twice,
  `OneToManyRelationships` missing, each parameter null and of the wrong JSON kinds, the lookup with only a `SchemaName`, the items of `OneToManyRelationships` typed, untyped, of the other kind, null and no object;
  `SolutionUniqueName` in the body, with and without the header `f6d2solution` or `f6d2nosuch`. The first item of
  `OneToManyRelationships` gets its own matrix: `@odata.type` with `#` first or last, without `#`, a number, null, the base name
  `RelationshipMetadataBase`, a base name of another root (`AttributeMetadata`), the other kind, unknown; a property the type does not
  have, of the other kind, without a public setter in the SDK (`IsManaged`), a `MetadataId`; `CascadeConfiguration` an array, an
  unknown cascade, `ReferencedEntity` and `SchemaName` a number; `SchemaName` and `@odata.type` given twice.
- **URL keys**: for `PUT EntityDefinitions(…)`, `POST EntityDefinitions(…)/Attributes`, `PUT …/Attributes(…)` (the table's key and the
  column's key), `DELETE EntityDefinitions(…)`, `DELETE …/Attributes(…)` (both keys), `DELETE RelationshipDefinitions(…)` and
  `DELETE GlobalOptionSetDefinitions(…)`: a name with a quote doubled, an unknown `MetadataId`, a `MetadataId` in braces, a name
  without quotes, a bare name, another key name, an empty key and spaces around the `=`; a create on a table given by `MetadataId`
  for a column that exists; a delete by `MetadataId` of a global choice a column uses.
- **updates by MetadataId**: per caller, `PUT EntityDefinitions(<MetadataId>)` and `PUT …/Attributes(<MetadataId>)` with a
  `DisplayName` that differs from the stored one (the label names the stored one), then the rows.
- **updates with a server-owned setting**: per caller, `PUT EntityDefinitions(LogicalName='new_f6d2other')` with a body that names
  the URL's table, a `DisplayName` that differs from the stored one and `IsIntersect` true, then the same with `ObjectTypeCode`; then
  the rows.
- **deletes by MetadataId**: per caller, `DELETE` by `MetadataId` of the table `new_f6d2made`, the column `new_f6d2gone` and the
  one-to-many, each remade before the caller, then the rows.

`creates.txt`, each case as the four callers, without the header, with `f6d2solution` and with `f6d2nosuch`:

- **POST EntityDefinitions**: the primary name column missing, given twice, a Memo, not marked `IsPrimaryName`; an explicit
  `EntitySetName`, one in upper case, a reserved one (`entitydefinitions`, `whoami`) and an invalid one; a `LogicalName`, an
  `EntitySetName` and a `SchemaName` (in another casing) another table has (an `EntitySetName` of another table in another casing
  cannot be built: upper-case letters are refused by the `EntitySetName` pattern first, a case of its own); a column given twice, a column and a primary name column
  without a publisher prefix; `OwnershipType` `BusinessOwned` and `OrganizationOwned`.
- **POST …/Attributes**: no `LogicalName`, an invalid one, one without a publisher prefix, a column that exists, a setting xrmverse
  does not model (`IsValidForAdvancedFind` false); on `new_f6d2other` under the probe's managed layer with no flag and with
  `CanCreateAttributes` 0.

### Cases pinned elsewhere

Not repeated here:

- `metadata-read-golden`: `EntityDefinitions?$select=LogicalName` (`webapi-entitydefinitions.json`),
  `EntityDefinitions(LogicalName='account')?$expand=Attributes` (`webapi-account-attributes.json`), the `Keys` of
  `new_crgelastic` (`webapi-elastic-keys.json`), `account.name` by name (`webapi-account-name.json`), and a column read with kept
  empty `AttributeType` and `AttributeTypeName` on `new_crgtracked.new_name` (`webapi-emptied-name.json`; `reads.txt` reads the same
  kind of setting on another column, in the column list and in `$expand`).
- `metadata-write-golden/faults.txt`: per route, the component that exists without the header, the table without its primary name
  column without the header, `OwnershipType` `TeamOwned`, `POST EntityDefinitions` with an empty object, a body that is not JSON and
  no body, a body that names another table or column, a one-to-many without its lookup or without `@odata.type`, a Customer request
  with one relationship or without `Lookup`, unknown tables, columns, relationships and choices by name; and in `rows.txt` the
  successes of every route with the default `EntitySetName`, without the header and with both headers.

## Findings

- **The requests the routes build.** On a success body sent with `MSCRM.SolutionUniqueName`, in the order the request holds them
  (the SDK constructors set the first ones; `SolutionUniqueName` is added last, and is absent without the header unless the body of
  `CreateCustomerRelationships` gives it): `UpdateEntity` (`Entity`, `MergeLabels` = false, `SolutionUniqueName`), `UpdateAttribute` (`Attribute`, `EntityName`,
  `MergeLabels`, `SolutionUniqueName`), `CreateOptionSet` (`OptionSet`), `DeleteEntity` (`LogicalName`), `DeleteAttribute`
  (`LogicalName`, `EntityLogicalName`), `DeleteRelationship` (`Name`), `DeleteOptionSet` (`Name`), `CreateOneToMany` (`Lookup`,
  `OneToManyRelationship`, `SolutionUniqueName`; result `RelationshipId`), `CreateManyToMany` (`IntersectEntitySchemaName`,
  `ManyToManyRelationship`, `SolutionUniqueName`; result `ManyToManyRelationshipId`), `CreateCustomerRelationships` (`Lookup`,
  `OneToManyRelationships` as a `OneToManyRelationshipMetadata[]`, `SolutionUniqueName`, in that order whatever the order of the body).
- **`$select` names.** `EntityDefinitions` accepts the 119 public instance property names of `EntityMetadata`, case-sensitively.
- **Column classes.** Each of the 21 public SDK classes assignable to `AttributeMetadata` has a model class with the same `WireType`
  (`AttributeMetadata`/`ColumnDefinition`, `EnumAttributeMetadata`/`ChoiceColumnBase`, `StringAttributeMetadata`/`TextColumn`,
  `MemoAttributeMetadata`/`MemoColumn`, `LookupAttributeMetadata`/`LookupColumn`, `PicklistAttributeMetadata`/`ChoiceColumn`,
  `MultiSelectPicklistAttributeMetadata`/`MultiChoiceColumn`, and the state, status, entity name, Boolean, big integer, date and time,
  decimal, double, file, image, integer, managed property, money and unique identifier classes with the column of the same name), and
  the two hierarchies answer alike which class is an instance of which.
- **Property types.** Every public property of the model's metadata hierarchy has a property of the same name in the SDK's, of the
  paired type (a model list for an SDK array, `LabelSet` for `Label`, the model enum for the SDK enum, a key dictionary for
  `KeyAttributeCollection`).
- **Fault texts.** A body the reader cannot read answers 400 "Invalid request body: " followed by the `System.Text.Json` message; no
  converter of xrmverse's own is involved. These messages name CLR types of the SDK: `Microsoft.Xrm.Sdk.Label`,
  `Microsoft.Xrm.Sdk.LocalizedLabelCollection`, `Microsoft.Xrm.Sdk.BooleanManagedProperty`,
  `Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevelManagedProperty`, `Microsoft.Xrm.Sdk.Metadata.OptionMetadataCollection`,
  `Microsoft.Xrm.Sdk.Metadata.StringFormatName`, ``System.Nullable`1[Microsoft.Xrm.Sdk.Metadata.OwnershipTypes]`` and the other
  nullable enums, and the abstract `Microsoft.Xrm.Sdk.Metadata.OptionSetMetadataBase` ("must specify a type discriminator"); an
  unknown `@odata.type` answers "Read unrecognized type discriminator id '…'"; a key given twice answers "An item with the same key
  has already been added. Key: …".
  The four `….RequiredLevel.Value` faults of `bodies.txt` name `Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevel` since the model
  reader, and were edited by hand.
- **Settings of an export.** For every table and column of `new_f6d2base`, `account` and `new_crgtracked` with kept empty
  `AttributeType` and `AttributeTypeName` (70 definitions), the model members of `ExportedSettings` written with `MetadataJson` give
  the same text as today's SDK members written with `MetadataSerializer`.
- **Repeatable.** The three files are the same on SQL Server and on PostgreSQL, run after run.
- **What the lists cover.** The SHA-256 of an unfiltered list in `reads.txt` covers every system table, choice and relationship of
  the organization: a later change of the seed or of a system column changes `reads.txt` by design, and needs a visible update of
  this golden, not a fix of the routes.

## Divergences

The outcome on today's code:

- **`EntityDefinitions` reads.** `$filter` accepts only `LogicalName eq '…'` (400 "Unsupported $filter …" otherwise); a key names a
  table case-sensitively (`LogicalName='NEW_F6D2BASE'` answers 404); a cast in lower case or without its namespace
  answers 400 "Unknown attribute metadata type '…'"; `$expand=OptionSet` or `GlobalOptionSet` on a column that has no options
  answers 400 (`reads.txt`).
- **`@odata.type` of a body.** A value in lower case, without its namespace or in the SDK's namespace answers 400 "Invalid request
  body: Read unrecognized type discriminator id '…'"; on a table body, any `@odata.type` string is accepted, of another type or unknown
  (`bodies.txt`).
- **Properties a type does not have.** A body with a property its type does not have, a property of another kind, a server-owned
  property (`ObjectTypeCode`, `MetadataId`, `IsCustomAttribute`) or a property without a public setter in the SDK (`IsIntersect`,
  `IsPrimaryName`, `IsManaged`) reaches the same check as the body without it (the existence check on a `POST`, the name check on a
  `PUT`). `ColumnNumber` on a new column answers 400 "… the property ColumnNumber is not modelled by xrmverse …". A `PUT` that names
  the URL's table with `IsIntersect` or `ObjectTypeCode` answers 400 "UpdateEntity cannot change … : xrmverse does not apply this
  property …" (`bodies.txt`).
- **A name with a quote doubled.** In a URL key, `''` reads as one quote: `LogicalName='new_f6d2''base'` looks for `new_f6d2'base`
  and answers 404 (`reads.txt`, `bodies.txt`).
- **A key given twice.** A body that repeats a property answers 400 "Invalid request body: An item with the same key has already been
  added. Key: …"; on `CreateCustomerRelationships` a `Lookup` or an item of `OneToManyRelationships` that repeats a property
  (`SchemaName`, `@odata.type`) answers 500 "An unexpected error occurred." (`bodies.txt`).
- **Texts that name CLR types.** The 400 texts of the reader name SDK and `System` types (see Findings) (`bodies.txt`).
- **A column without `LogicalName`.** `POST …/Attributes` with a `SchemaName` and no `LogicalName` answers 400 "Invalid attribute
  logical name ''" (`creates.txt`).
- **`EntitySetName`.** A value with upper-case letters answers 400 "Invalid EntitySetName …"; reserved names are matched ignoring case
  (`creates.txt`).
- **URL keys.** An empty key answers 404 with no body on `PUT` and `POST`, and 404 "Resource not found for the segment '…'" on
  `DELETE`; a name without quotes, a bare name, another key name (`Name=` on a table or column, `LogicalName=` on a global choice) and
  spaces around the `=` answer 400 "Invalid … key '…': use …"; a `MetadataId` in braces is read as the id (`bodies.txt`).
- **A choice in use.** `DELETE GlobalOptionSetDefinitions(…)` of a global choice a column uses answers 400 "The component cannot be
  deleted because it is referenced by attribute '…'." (`bodies.txt`).

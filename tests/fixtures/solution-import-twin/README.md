# Solution import twin pin (S.2g2c)

What `tests/Xrmd.Solution.Tests/MetadataDifferencesTwinTests.cs` records of the comparisons the solution import makes between a
component of a solution file and the same component in xrmverse (`MetadataDifferences`), on the code before the importer's metadata
half moves onto the model types (plan S.2g2c). This is a **twin pin** of the import's comparisons, not an import or export golden: it
records no answer, row or file of the server. S.2g2c keeps this file byte-identical after every task.

The same write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and an
existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

| File | Holds |
|---|---|
| `metadata-differences.txt` | One line for each case of the corpus, in corpus order: `{case}: {differences}` with the differences joined by ` \| `, `{case}: none` when there is none, and `true` or `false` for a label case. |

## The cases

Every case is built as model objects (`current`, the object in xrmverse, and `file`, the object of the solution file) and named
`{group} {case}`:

- `attribute`: each column type the import maps (text, memo, integer, big integer, decimal, double, money, boolean, date and time,
  choice, multi-select choice, state, status, entity name, file, image, unique identifier, and the lookup in four forms: plain,
  customer, owner and party list), as `same` (against a clone of itself), `type` (against a column of another type) and, for each
  property the comparison reads for that type, `differs`, `current none` (the current side left null) and `file none`, each with the
  flag `system` false and true. State, status, entity name, big integer, file and image columns have a case for a property the
  comparison does not read for them: the line says `none`, which pins that they are compared by their type only.
- `entity`: the ownership (every pair of user, organization, team, none and null), the primary id and primary name attributes and the
  entity set name (other case, other name, one side null), `IsActivity` (null, false and true on each side) and `ActivityTypeMask`.
- `relationship`: the one-to-many members (entities, referencing attribute, hierarchical flag, each cascade action with the cascade
  configuration present, absent and empty), the many-to-many members, and the kind of each side.
- `labels`: whether every label of the file is among the labels of xrmverse (both null, one null, same, a subset, another text,
  another language, another case, no labels, the base-language label alone).

## How the test reads the running code

The test finds the public static member of `MetadataDifferences` (`OfAttribute`, `OfEntity`, `OfRelationship`, `LabelsMatch`) whose
first parameter takes the model object, and calls it by reflection. While the class has only members of the SDK metadata types,
it calls those with the SDK form of each object (`SdkMetadataBridge.ToSdk`), as the importer saw its package items and the store's
definitions. The test therefore compiles and reads the same whichever of the two exist.

## What the pin showed on the code as it was

- A type difference is written with the wire name of the column type without `AttributeMetadata` (`String`, `Picklist`,
  `MultiSelectPicklist`), and a relationship kind difference with the wire name of the relationship (`OneToManyRelationshipMetadata`).
- A customer, owner or party list column and a plain lookup are one type: they are compared by their targets, in order-insensitive
  text. A state, status or entity name column is never compared by its choice, and an entity name column is not a choice column of
  the comparison; the comparison reads the choice of a choice and a multi-select choice column only.
- Without a cascade configuration on the current side, each action reads as `NoCascade`; a missing date and time behavior reads as
  `UserLocal`; a missing source type reads as 0.
- A number is compared as a double (`1` equals `1.0`); a label is compared by its text and language, never by reference.

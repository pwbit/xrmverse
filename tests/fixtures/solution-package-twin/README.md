# Solution package twin pin (S.2g2b)

What `tests/Xrmd.Integration.Tests/SolutionPackageTwinTests.cs` records of the solution package (`SolutionPackage`), the value the
reader hands to the importer, the writer and the layer payloads, on the code before the package moves onto the model types
(plan S.2g2b). This is a **twin pin** of the package, not an import or export golden: it records no answer, row or file of the
server. S.2g2b and S.2g2c keep these files byte-identical.

The same write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and an
existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

| File | Holds |
|---|---|
| `package-lists.txt` | One section `## {input}` for each solution file the import goldens use (`s2g2unmanaged`, the same without the field permission, `s2g2plugin`, `s2g2managed` 1.0.0.0 and 2.0.0.0, `XrmverseFixture`, the same with the `RealExportShapes` overlay, `xrmCalcTest_1_0_0_4.zip`, `xrmdWfTest_1_0_0_2.zip`) and for `s2g2t labels` (the unmanaged file with the display name of `new_s2g2item` in 1036 only and the description of `new_s2g2choice` in 1033 and 1036). |
| `package-lists-openproject365.txt` | The same section for `OpenProject365_1_0_1_1.zip`, an export that is not public; its test is skipped where the export is missing. |
| `diff-solutions.txt` | The diff solutions of the migration (`DiffSolutionBuilder.Build`) for four scenarios: one publisher, two publishers, an archive entry, and a column of another publisher on a new table. For each solution: its name, its version (build date and time written as `{date}.{time}`), and the text of its `solution.xml` and `customizations.xml`. |

A section of `package-lists*.txt` has, in this order:

- one line for each item of the package's lists: `entity {logicalName}`, `lookup {entity}.{column}`, `relationship {SchemaName}`,
  `choice {Name}`, each followed by `sdk {SHA-256 of the SDK JSON} model {SHA-256 of the model JSON}`;
- the labels, with the same two digests: `label publisher`, `label solution`, `label solution description` (`none` when the file gives
  none), `label relationship {SchemaName}`, `label customapi {UniqueName} displayname|description` and
  `label customapi {UniqueName}.{field} displayname|description`;
- what the writer makes of the package: `writer solution.xml`, `writer customizations.xml` (SHA-256 of the document) and
  `writer file {path}` (SHA-256 of the file, or `built at test time` for an assembly built with the tests);
- for each component source of the package (type and key, in order): `payload {type} {key} {SHA-256}`, the layer payload of that
  component, followed, indented, by the item lines of the package that a restore of that one payload reads, or `restore refused`
  with the fault when the payload does not read back alone.

The SDK JSON is the form of `MetadataSerializer`, the model JSON the form of `MetadataJson`. The test reads every item and label as
`object` and converts it by its runtime type, so that it compiles and reads the same whichever types the package's lists hold.

## What the pin checked on the code as it was

- Every input above reads with `CustomizationsReader`. A restore of three component payloads is refused when read alone, because
  the formula file of a calculated or rollup column is not in the payload: the rollup column `account.xrmv_treebudget` and the
  calculated columns `xrmv_calcorder.xrmv_accountbudget` and `xrmv_calcorder.xrmv_total` of `xrmCalcTest_1_0_0_4.zip`
  (`restore refused` lines).
- Each item and label crosses from its SDK form to its model form and back, and from its model form to its SDK form and back, with the
  same JSON, with one exception: an option the reader builds with `new OptionMetadata(label, value)` has no `ExternalValue`, and
  comes back from the model with the empty one that the parameterless constructor sets. The test accepts that single difference and
  no other; the digests above are those of the objects as the reader builds them.
- A label's base-language text (`UserLocalizedLabel`) is the text of the file's base language, else the first label of the file
  (not none): `s2g2t labels` pins it for a display name given in 1036 only.
- `RelationshipDescriptions` finds each of its keys upper-cased.
- The importer and the writer compare labels by value (`string.Equals` on the text and the language), never by reference.
- The importer writes to items of the package's own lists, not to clones: `MetadataId` on attributes and lookups, and `Targets` of
  the lookup of an existing relationship (set to null); it reads `MetadataId` back from the same objects afterwards. The layer
  payloads and the layer import read neither property. A relationship is cloned before the importer changes it.

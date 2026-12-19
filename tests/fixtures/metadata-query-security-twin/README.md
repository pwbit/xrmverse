# Metadata, query and security twin pins (S.2i1)

What the metadata store's type-name texts, the field security, the condition values of an SDK caller's query and the custom API
type checks do today, written once from the code before those paths leave the Microsoft SDK types for xrmverse's model types, and
compared on every later run. These files are **twin pins**: they hold what our own members answer for a fixed corpus. They are not
goldens of a stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `type-texts.txt` | `MetadataQuerySecurityTwinTests.Type_texts_are_todays` (`tests/Xrmd.Integration.Tests/`) | one section per concrete column type of the model (`=== {type} ===`): whether the store adds a column of that type to the table `sx_types`, the column used (that one, or else the first column of that type the organization publishes), and the outcome of `IMetadataStore.UpdateAttributeAsync` changing it to a text column, changing the text column `sx_text` to that type, and changing it to its own type; then one section per concrete choice-set type: the outcome of `CreateOptionSetAsync` and `UpdateOptionSetAsync` with a global choice of that kind |
| `field-security.txt` | `MetadataQuerySecurityTwinTests.Field_security_is_todays` (`tests/Xrmd.Integration.Tests/`) | for a table `sx_secured` with a secured column of every type the field security can secure: `FieldSecurity.IsSecured` for every column of every published table (the columns it answers true for) and column by column on `sx_secured`; `FieldSecurity.ForAsync` for two users and the administrator on `sx_secured`, `account` and a table that does not exist (each column of the set with its answers); `FieldSecurity.SharesAsync` for the same callers on two records with every column name of `sx_secured` and an unknown name, in lower and upper case; names in upper case, before and after the table is read |
| `sdk-condition-values.txt` | `MetadataQuerySecurityTwinTests.Sdk_condition_values_are_todays` (`tests/Xrmd.Query.Tests/`) | one section per column of `pb_project` (`TestMetadata`), operator (`Equal`, `In`, `Between`, `NotNull`) and condition value (`Money`, `OptionSetValue`, `EntityReference`, `OptionSetValueCollection`, `object[]` mixing them with primitives, with a null and nested, `List<object>` of them, null, `string`, `int`, `decimal`, `Guid`, `DateTime`, `bool`; an array also spread over the values of `In`): the SQL Server text `QueryExpressionReader.Read` and `SqlQueryCompiler.Compile` give and every parameter (name, `DbType`, CLR type, invariant value), or the exception's type and text; then the same for a `QueryByAttribute` |
| `custom-api-types.txt` | `MetadataQuerySecurityTwinTests.Custom_api_types_are_todays` (`tests/Xrmd.Pipeline.Tests/`) | one section per `CustomApiType` value 0–12 and 13: `CustomApiValidator.Describe`; `CustomApiValidator.Fits` of a field of that type with a sample of every SDK and model value type, each primitive and null; `CustomApiValidator.Complete` of an API declaring one response property of that type, given each sample and an undeclared key (the fault's status, code and text, or the dropped keys and every output value); then the defaults of an API declaring one property of each type and given none |

Every value is printed with its kind (the CLR type name of a value, the type name a text prints) and its invariant text; an exception
as its type and text.

## How each test reaches the code

- The two integration tests run on an organization on a database of its own (`XrmdFixture.WithOwnDatabase`), so every published table
  is a seeded one or one the test creates (prefix `sx`). Writes whose outcome is pinned run in a transaction that is rolled back.
- Every member is reached through its public entry point (`IMetadataStore`, `FieldSecurity`, `QueryExpressionReader`,
  `SqlQueryCompiler`, `CustomApiValidator`) or, for `CustomApiValidator.Complete`, through the `InternalsVisibleTo` the pipeline tests
  already have, with signatures this plan does not change, so the tests compile and read the same before and after the ports.

## Normalisation

The two records of `field-security.txt` are written `{record 1}` and `{record 2}`; the users are named by their role in the test,
never by id. Every other id and date is fixed in the tests. Every list is ordered by an ordinal key in C#, so the same files pass on
SQL Server and on PostgreSQL.

## Facts found while pinning

- Every type name the refusal texts print (`BigIntAttributeMetadata`, `PicklistAttributeMetadata`, `EntityNameAttributeMetadata`,
  `StateAttributeMetadata`, `AttributeMetadata`, `ManagedPropertyAttributeMetadata`, `BooleanOptionSetMetadata` and the others)
  equals the wire type name of its model type.
- The store adds no column of the base `ColumnDefinition` type or of `ManagedPropertyColumn` (no SQL mapping), and the organization
  publishes none: for those two types only the change side of a text is reached. An `EntityNameColumn` cannot be added; the pin uses
  `activitymimeattachment.objecttypecode`.
- The reader converts `Money`, `OptionSetValue`, `EntityReference`, `OptionSetValueCollection` and the elements of an `object[]` (nested
  arrays included) to their model values before the compiler sees them; a `List<object>` is not converted. An array or a list given as
  one value is refused as a value of any column; spread over the values of `In`, each element is coerced on its own.
- A table or column name in upper case reads the same answers as in lower case.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit" or "twin pin … written, review and
commit"); an existing file is never rewritten. These files are not edited once written: a pin that fails is a change of behaviour.
They keep their bytes (`-text` in `.gitattributes`).

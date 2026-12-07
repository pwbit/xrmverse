-- The creation order of a table's attributes, so that loading the metadata (at start, after PublishXml or PublishAllXml, after
-- an import) gives each table its attributes in the order the running cache has them: the order they were created in. Before
-- this column the load ordered them by logical name, so the order changed with a reload (an AllColumns read, the metadata of
-- a table). The rows already stored are numbered in logical name order, the order a load gave them until now.
-- Guarded, so the script can be applied again without failing.

IF COL_LENGTH(N'meta.attribute', N'creation_order') IS NULL
    ALTER TABLE meta.attribute ADD creation_order int NULL;
GO

UPDATE a SET creation_order = n.position
FROM meta.attribute a
JOIN (SELECT metadata_id, ROW_NUMBER() OVER (PARTITION BY entity_logical_name ORDER BY logical_name) AS position
      FROM meta.attribute) n ON n.metadata_id = a.metadata_id
WHERE a.creation_order IS NULL;
GO

ALTER TABLE meta.attribute ALTER COLUMN creation_order int NOT NULL;
GO

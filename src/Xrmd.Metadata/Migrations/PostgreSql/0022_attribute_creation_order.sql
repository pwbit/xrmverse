-- The creation order of a table's attributes: see the SQL Server migration of the same name. The rows already stored are
-- numbered in logical name order, the order a load gave them until now.

ALTER TABLE meta.attribute ADD COLUMN IF NOT EXISTS creation_order integer NULL;

UPDATE meta.attribute a SET creation_order = n.position
FROM (SELECT metadata_id, ROW_NUMBER() OVER (PARTITION BY entity_logical_name ORDER BY logical_name) AS position
      FROM meta.attribute) n
WHERE n.metadata_id = a.metadata_id AND a.creation_order IS NULL;

ALTER TABLE meta.attribute ALTER COLUMN creation_order SET NOT NULL;

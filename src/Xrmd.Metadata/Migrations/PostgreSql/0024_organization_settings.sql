-- Organization settings (S.2m2, Decision 1): see the SQL Server migration of the same name. One row per setting of the
-- organization itself; only the organization's own process writes a row, at its startup, so no row is written here.
-- recorded_on is timestamptz, as every datetime2 column of the baseline: the instant is stored in UTC whatever the session's zone.

CREATE TABLE IF NOT EXISTS meta.organization_setting (
    name        varchar(128) NOT NULL,
    value       varchar(400) NOT NULL,
    recorded_on timestamptz  NOT NULL,
    CONSTRAINT "PK_meta_organization_setting" PRIMARY KEY (name)
);

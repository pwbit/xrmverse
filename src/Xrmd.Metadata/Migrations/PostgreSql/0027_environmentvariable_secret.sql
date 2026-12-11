-- Secret environment variables (plan X.18): see the SQL Server migration of the same name. One row per environmentvariablevalue
-- record, outside the data tables; the value is the protected string of the server's secret protector.

CREATE TABLE IF NOT EXISTS meta.environmentvariable_secret (
    environmentvariablevalueid uuid        NOT NULL,
    protectedvalue             text        NOT NULL,
    modifiedon                 timestamptz NOT NULL,
    CONSTRAINT "PK_meta_environmentvariable_secret" PRIMARY KEY (environmentvariablevalueid)
);

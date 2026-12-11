-- Secret environment variables (plan X.18): the value of a variable of type Secret is kept here, encrypted by the server's secret
-- protector (never plain text), outside the data tables, so that no read path (Retrieve, queries, FetchXML, TDS, change tracking,
-- the Web API, audit, export) can return it. One row per environmentvariablevalue record; the row goes with the record.
-- Platform state of the organization, never a solution component.
-- Every CREATE is guarded by an existence check, so the script can be applied again without failing.

IF OBJECT_ID(N'meta.environmentvariable_secret', N'U') IS NULL
    CREATE TABLE meta.environmentvariable_secret (
        environmentvariablevalueid uniqueidentifier NOT NULL,
        protectedvalue             nvarchar(max)    NOT NULL,
        modifiedon                 datetime2        NOT NULL,
        CONSTRAINT PK_meta_environmentvariable_secret PRIMARY KEY (environmentvariablevalueid)
    );
GO

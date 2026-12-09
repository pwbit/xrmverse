-- Organization settings (S.2m2, Decision 1): settings of the organization itself, one row per setting, that no API reaches. The
-- first is 'sdk-mode', the SDK the organization uses ('standard': the Microsoft SDK, 'none': the xrmverse SDK), fixed when it is
-- created. Only the organization's own process writes a row, at its startup, after this script ran: a script cannot know the
-- SDK of the process that serves the database, so no row is written here, and no script changes one.
-- Every CREATE is guarded by an existence check, so the script can be applied again without failing.

IF OBJECT_ID(N'meta.organization_setting', N'U') IS NULL
    CREATE TABLE meta.organization_setting (
        name        nvarchar(128) NOT NULL,
        value       nvarchar(400) NOT NULL,
        recorded_on datetime2     NOT NULL,
        CONSTRAINT PK_meta_organization_setting PRIMARY KEY (name)
    );
GO

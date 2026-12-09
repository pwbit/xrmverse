-- Git-connected solutions (plan X.17a): platform state of the organization, never solution components and never in an export.
-- meta.git_binding binds an unmanaged solution to a Git repository (one binding per solution); meta.git_credential holds the
-- credential of the binding as the protected string the server's secret protector produced (never plain text); meta.git_event is the
-- always-on log of Git events (written whether or not the organization audits); meta.organization_profile is a single row that says
-- what the organization is for (kind: development, test, production; null = not set).
-- Every CREATE is guarded by an existence check, so the script can be applied again without failing.

IF OBJECT_ID(N'meta.git_binding', N'U') IS NULL
    CREATE TABLE meta.git_binding (
        solutionid uniqueidentifier NOT NULL,
        solution   nvarchar(128)    NOT NULL,
        remote     nvarchar(1024)   NOT NULL,
        host       varchar(16)      NOT NULL,
        branch     nvarchar(255)    NOT NULL CONSTRAINT DF_meta_git_binding_branch DEFAULT N'main',
        folder     nvarchar(512)    NOT NULL,
        createdon  datetime2        NOT NULL,
        createdby  uniqueidentifier NOT NULL,
        CONSTRAINT PK_meta_git_binding PRIMARY KEY (solutionid),
        CONSTRAINT UQ_meta_git_binding_solution UNIQUE (solution),
        CONSTRAINT CK_meta_git_binding_host CHECK (host IN ('github', 'azuredevops', 'gitlab'))
    );
GO

IF OBJECT_ID(N'meta.git_credential', N'U') IS NULL
    CREATE TABLE meta.git_credential (
        solutionid uniqueidentifier NOT NULL,
        kind       varchar(16)      NOT NULL,
        value      nvarchar(max)    NOT NULL,
        CONSTRAINT PK_meta_git_credential PRIMARY KEY (solutionid),
        CONSTRAINT FK_meta_git_credential_binding FOREIGN KEY (solutionid) REFERENCES meta.git_binding (solutionid) ON DELETE CASCADE,
        CONSTRAINT CK_meta_git_credential_kind CHECK (kind IN ('githubApp', 'token'))
    );
GO

IF OBJECT_ID(N'meta.git_event', N'U') IS NULL
    CREATE TABLE meta.git_event (
        eventid       bigint           IDENTITY(1,1) NOT NULL,
        occurredon    datetime2        NOT NULL,
        userid        uniqueidentifier NOT NULL,
        kind          varchar(64)      NOT NULL,
        solution      nvarchar(128)    NOT NULL,
        detail        nvarchar(2000)   NOT NULL,
        correlationid nvarchar(128)    NOT NULL,
        CONSTRAINT PK_meta_git_event PRIMARY KEY (eventid)
    );
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'meta.git_event') AND name = N'IX_meta_git_event_occurredon')
    CREATE INDEX IX_meta_git_event_occurredon ON meta.git_event (occurredon DESC, eventid DESC);
GO

IF OBJECT_ID(N'meta.organization_profile', N'U') IS NULL
    CREATE TABLE meta.organization_profile (
        profileid int         NOT NULL CONSTRAINT DF_meta_organization_profile_id DEFAULT 1,
        kind      varchar(16) NULL,
        CONSTRAINT PK_meta_organization_profile PRIMARY KEY (profileid),
        CONSTRAINT CK_meta_organization_profile_single CHECK (profileid = 1),
        CONSTRAINT CK_meta_organization_profile_kind CHECK (kind IS NULL OR kind IN ('development', 'test', 'production'))
    );
GO

IF NOT EXISTS (SELECT 1 FROM meta.organization_profile)
    INSERT INTO meta.organization_profile (profileid, kind) VALUES (1, NULL);
GO

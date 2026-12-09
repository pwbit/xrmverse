-- Git edit sessions (plan X.17b): platform state of the organization, never solution components and never in an export.
-- meta.git_binding.appfile is the repository path of the app definition (app.yaml) of an application solution (null = none).
-- meta.git_session is one edit session of a bound solution; the lock is the unique filtered index on solutionid for the states
-- active and finishing, so at most one session per solution is open, whoever starts it. meta.git_commit_queue holds the commits
-- the worker still has to push, oldest first (git_session.headcommit is the last commit the worker wrote on the session branch,
-- null until the first: the parent the next commit expects, so a foreign push is detected and never overwritten); at most one row per session is pending (changes coalesce into it).
-- git_session.pushparent and pushdigest describe a push the worker started and has not recorded yet (its parent, and the SHA-256 of the owned
-- files it produces): when the answer of a push is lost, the worker recognizes its own commit on the branch instead of taking it for a foreign one.
-- git_session.withconflicts is what the finish asked for: when main changed a path the session changed too, open the pull request from the
-- per-save session branch (true) instead of refusing (null or false). git_session.prparent and prcommit describe the commit the finisher wrote on
-- {branch}-pr (the main head it was built on, and its sha once the host answered): a -pr branch is reused only when its head is that commit.
-- git_session.finishattempts and finishretryon are the backoff of a finish whose host could not be reached (30 s doubling to 15 minutes).
-- Sessions and queue rows go with the binding (ON DELETE CASCADE): unbinding is refused while a session is open, so only finished
-- or broken sessions are removed with it. Every CREATE is guarded by an existence check, so the script can be applied again.

IF COL_LENGTH(N'meta.git_binding', N'appfile') IS NULL
    ALTER TABLE meta.git_binding ADD appfile nvarchar(400) NULL;
GO

IF OBJECT_ID(N'meta.git_session', N'U') IS NULL
    CREATE TABLE meta.git_session (
        sessionid     uniqueidentifier NOT NULL,
        solutionid    uniqueidentifier NOT NULL,
        userid        uniqueidentifier NOT NULL,
        startedon     datetime2        NOT NULL,
        branch        nvarchar(255)    NOT NULL,
        basecommit    varchar(64)      NOT NULL,
        headcommit    varchar(64)      NULL,
        pushparent    varchar(64)      NULL,
        pushdigest    varchar(64)      NULL,
        state         varchar(16)      NOT NULL,
        pullrequesturl nvarchar(2000)  NULL,
        conflicts     nvarchar(max)    NULL,
        lasterror     nvarchar(2000)   NULL,
        withconflicts bit              NULL,
        prparent      varchar(64)      NULL,
        prcommit      varchar(64)      NULL,
        finishattempts int             NULL,
        finishretryon datetime2        NULL,
        CONSTRAINT PK_meta_git_session PRIMARY KEY (sessionid),
        CONSTRAINT FK_meta_git_session_binding FOREIGN KEY (solutionid) REFERENCES meta.git_binding (solutionid) ON DELETE CASCADE,
        CONSTRAINT CK_meta_git_session_state CHECK (state IN ('active', 'finishing', 'finished', 'broken'))
    );
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'meta.git_session') AND name = N'UX_meta_git_session_lock')
    CREATE UNIQUE INDEX UX_meta_git_session_lock ON meta.git_session (solutionid) WHERE state IN ('active', 'finishing');
GO

IF OBJECT_ID(N'meta.git_commit_queue', N'U') IS NULL
    CREATE TABLE meta.git_commit_queue (
        queueid     bigint        IDENTITY(1,1) NOT NULL,
        sessionid   uniqueidentifier NOT NULL,
        enqueuedon  datetime2     NOT NULL,
        state       varchar(16)   NOT NULL,
        attempts    int           NOT NULL CONSTRAINT DF_meta_git_commit_queue_attempts DEFAULT 0,
        nextattempt datetime2     NOT NULL,
        lasterror   nvarchar(2000) NULL,
        commitsha   varchar(64)   NULL,
        CONSTRAINT PK_meta_git_commit_queue PRIMARY KEY (queueid),
        CONSTRAINT FK_meta_git_commit_queue_session FOREIGN KEY (sessionid) REFERENCES meta.git_session (sessionid) ON DELETE CASCADE,
        CONSTRAINT CK_meta_git_commit_queue_state CHECK (state IN ('pending', 'running', 'done', 'held', 'failed'))
    );
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'meta.git_commit_queue') AND name = N'UX_meta_git_commit_queue_pending')
    CREATE UNIQUE INDEX UX_meta_git_commit_queue_pending ON meta.git_commit_queue (sessionid) WHERE state = 'pending';
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'meta.git_commit_queue') AND name = N'IX_meta_git_commit_queue_session')
    CREATE INDEX IX_meta_git_commit_queue_session ON meta.git_commit_queue (sessionid, queueid);
GO

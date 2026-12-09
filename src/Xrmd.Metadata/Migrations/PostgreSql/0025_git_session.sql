-- Git edit sessions (plan X.17b): see the SQL Server migration of the same name. Platform state, never solution components.

ALTER TABLE meta.git_binding ADD COLUMN IF NOT EXISTS appfile text NULL
    CONSTRAINT "CK_meta_git_binding_appfile_len" CHECK (char_length(appfile) <= 400);

CREATE TABLE IF NOT EXISTS meta.git_session (
    sessionid      uuid        NOT NULL,
    solutionid     uuid        NOT NULL,
    userid         uuid        NOT NULL,
    startedon      timestamptz NOT NULL,
    branch         text        NOT NULL,
    basecommit     text        NOT NULL,
    headcommit     text        NULL,
    pushparent     text        NULL,
    pushdigest     text        NULL,
    state          citext      NOT NULL,
    pullrequesturl text        NULL,
    conflicts      text        NULL,
    lasterror      text        NULL,
    withconflicts  boolean     NULL,
    prparent       text        NULL,
    prcommit       text        NULL,
    finishattempts integer     NULL,
    finishretryon  timestamptz NULL,
    CONSTRAINT "PK_meta_git_session" PRIMARY KEY (sessionid),
    CONSTRAINT "FK_meta_git_session_binding" FOREIGN KEY (solutionid) REFERENCES meta.git_binding (solutionid) ON DELETE CASCADE,
    CONSTRAINT "CK_meta_git_session_state" CHECK (state IN ('active', 'finishing', 'finished', 'broken')),
    -- The lengths of the SQL Server columns, so that both providers refuse the same values.
    CONSTRAINT "CK_meta_git_session_branch_len" CHECK (char_length(branch) <= 255),
    CONSTRAINT "CK_meta_git_session_basecommit_len" CHECK (char_length(basecommit) <= 64),
    CONSTRAINT "CK_meta_git_session_headcommit_len" CHECK (char_length(headcommit) <= 64),
    CONSTRAINT "CK_meta_git_session_pushparent_len" CHECK (char_length(pushparent) <= 64),
    CONSTRAINT "CK_meta_git_session_pushdigest_len" CHECK (char_length(pushdigest) <= 64),
    CONSTRAINT "CK_meta_git_session_prparent_len" CHECK (char_length(prparent) <= 64),
    CONSTRAINT "CK_meta_git_session_prcommit_len" CHECK (char_length(prcommit) <= 64),
    CONSTRAINT "CK_meta_git_session_state_len" CHECK (char_length(state::text) <= 16),
    CONSTRAINT "CK_meta_git_session_pullrequesturl_len" CHECK (char_length(pullrequesturl) <= 2000),
    CONSTRAINT "CK_meta_git_session_lasterror_len" CHECK (char_length(lasterror) <= 2000)
);

CREATE UNIQUE INDEX IF NOT EXISTS "UX_meta_git_session_lock" ON meta.git_session (solutionid) WHERE state IN ('active', 'finishing');

CREATE TABLE IF NOT EXISTS meta.git_commit_queue (
    queueid     bigint      GENERATED ALWAYS AS IDENTITY,
    sessionid   uuid        NOT NULL,
    enqueuedon  timestamptz NOT NULL,
    state       citext      NOT NULL,
    attempts    integer     NOT NULL DEFAULT 0,
    nextattempt timestamptz NOT NULL,
    lasterror   text        NULL,
    commitsha   text        NULL,
    CONSTRAINT "PK_meta_git_commit_queue" PRIMARY KEY (queueid),
    CONSTRAINT "FK_meta_git_commit_queue_session" FOREIGN KEY (sessionid) REFERENCES meta.git_session (sessionid) ON DELETE CASCADE,
    CONSTRAINT "CK_meta_git_commit_queue_state" CHECK (state IN ('pending', 'running', 'done', 'held', 'failed')),
    CONSTRAINT "CK_meta_git_commit_queue_state_len" CHECK (char_length(state::text) <= 16),
    CONSTRAINT "CK_meta_git_commit_queue_lasterror_len" CHECK (char_length(lasterror) <= 2000),
    CONSTRAINT "CK_meta_git_commit_queue_commitsha_len" CHECK (char_length(commitsha) <= 64)
);

CREATE UNIQUE INDEX IF NOT EXISTS "UX_meta_git_commit_queue_pending" ON meta.git_commit_queue (sessionid) WHERE state = 'pending';
CREATE INDEX IF NOT EXISTS "IX_meta_git_commit_queue_session" ON meta.git_commit_queue (sessionid, queueid);

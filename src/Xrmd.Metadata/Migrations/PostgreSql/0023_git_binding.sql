-- Git-connected solutions (plan X.17a): see the SQL Server migration of the same name. Platform state, never solution components.

CREATE TABLE IF NOT EXISTS meta.git_binding (
    solutionid uuid         NOT NULL,
    solution   citext       NOT NULL,
    remote     text         NOT NULL,
    host       citext       NOT NULL,
    branch     text         NOT NULL DEFAULT 'main',
    folder     text         NOT NULL,
    createdon  timestamptz  NOT NULL,
    createdby  uuid         NOT NULL,
    CONSTRAINT "PK_meta_git_binding" PRIMARY KEY (solutionid),
    CONSTRAINT "UQ_meta_git_binding_solution" UNIQUE (solution),
    CONSTRAINT "CK_meta_git_binding_host" CHECK (host IN ('github', 'azuredevops', 'gitlab')),
    -- The lengths of the SQL Server columns, so that both providers refuse the same values.
    CONSTRAINT "CK_meta_git_binding_solution_len" CHECK (char_length(solution::text) <= 128),
    CONSTRAINT "CK_meta_git_binding_remote_len" CHECK (char_length(remote) <= 1024),
    CONSTRAINT "CK_meta_git_binding_branch_len" CHECK (char_length(branch) <= 255),
    CONSTRAINT "CK_meta_git_binding_folder_len" CHECK (char_length(folder) <= 512)
);

CREATE TABLE IF NOT EXISTS meta.git_credential (
    solutionid uuid   NOT NULL,
    kind       citext NOT NULL,
    value      text   NOT NULL,
    CONSTRAINT "PK_meta_git_credential" PRIMARY KEY (solutionid),
    CONSTRAINT "FK_meta_git_credential_binding" FOREIGN KEY (solutionid) REFERENCES meta.git_binding (solutionid) ON DELETE CASCADE,
    CONSTRAINT "CK_meta_git_credential_kind" CHECK (kind IN ('githubApp', 'token')),
    CONSTRAINT "CK_meta_git_credential_kind_len" CHECK (char_length(kind::text) <= 16)
);

CREATE TABLE IF NOT EXISTS meta.git_event (
    eventid       bigint      GENERATED ALWAYS AS IDENTITY,
    occurredon    timestamptz NOT NULL,
    userid        uuid        NOT NULL,
    kind          citext      NOT NULL,
    solution      citext      NOT NULL,
    detail        text        NOT NULL,
    correlationid text        NOT NULL,
    CONSTRAINT "PK_meta_git_event" PRIMARY KEY (eventid),
    CONSTRAINT "CK_meta_git_event_kind_len" CHECK (char_length(kind::text) <= 64),
    CONSTRAINT "CK_meta_git_event_solution_len" CHECK (char_length(solution::text) <= 128),
    CONSTRAINT "CK_meta_git_event_detail" CHECK (char_length(detail) <= 2000),
    CONSTRAINT "CK_meta_git_event_correlationid_len" CHECK (char_length(correlationid) <= 128)
);

CREATE INDEX IF NOT EXISTS "IX_meta_git_event_occurredon" ON meta.git_event (occurredon DESC, eventid DESC);

CREATE TABLE IF NOT EXISTS meta.organization_profile (
    profileid integer NOT NULL DEFAULT 1,
    kind      citext  NULL,
    CONSTRAINT "PK_meta_organization_profile" PRIMARY KEY (profileid),
    CONSTRAINT "CK_meta_organization_profile_single" CHECK (profileid = 1),
    CONSTRAINT "CK_meta_organization_profile_kind" CHECK (kind IS NULL OR kind IN ('development', 'test', 'production'))
);

INSERT INTO meta.organization_profile (profileid, kind) VALUES (1, NULL) ON CONFLICT (profileid) DO NOTHING;

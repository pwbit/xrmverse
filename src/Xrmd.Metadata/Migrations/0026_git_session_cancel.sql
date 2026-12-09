-- Cancel of a Git edit session (plan X.17c): two more session states. cancelling: a cancel is restoring the organization to the bound
-- branch; the session still holds the lock. cancelled: the cancel completed and the lock is released. The lock index therefore covers
-- active, finishing and cancelling. The check and the index are replaced only while they lack the new states, so the script can be
-- applied again.

IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'meta.git_session') AND name = N'CK_meta_git_session_state'
           AND definition NOT LIKE N'%cancelled%')
    ALTER TABLE meta.git_session DROP CONSTRAINT CK_meta_git_session_state;
GO

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'meta.git_session') AND name = N'CK_meta_git_session_state')
    ALTER TABLE meta.git_session ADD CONSTRAINT CK_meta_git_session_state
        CHECK (state IN ('active', 'finishing', 'finished', 'broken', 'cancelling', 'cancelled'));
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'meta.git_session') AND name = N'UX_meta_git_session_lock'
           AND filter_definition NOT LIKE N'%cancelling%')
    DROP INDEX UX_meta_git_session_lock ON meta.git_session;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'meta.git_session') AND name = N'UX_meta_git_session_lock')
    CREATE UNIQUE INDEX UX_meta_git_session_lock ON meta.git_session (solutionid) WHERE state IN ('active', 'finishing', 'cancelling');
GO

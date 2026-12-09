-- Cancel of a Git edit session (plan X.17c): see the SQL Server migration of the same name. The check and the lock index are replaced
-- (drop if present, then create), so the script can be applied again.

ALTER TABLE meta.git_session DROP CONSTRAINT IF EXISTS "CK_meta_git_session_state";
ALTER TABLE meta.git_session ADD CONSTRAINT "CK_meta_git_session_state"
    CHECK (state IN ('active', 'finishing', 'finished', 'broken', 'cancelling', 'cancelled'));

DROP INDEX IF EXISTS meta."UX_meta_git_session_lock";
CREATE UNIQUE INDEX "UX_meta_git_session_lock" ON meta.git_session (solutionid) WHERE state IN ('active', 'finishing', 'cancelling');

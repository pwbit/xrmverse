import { Button, makeStyles, MessageBar, MessageBarActions, MessageBarBody, tokens } from '@fluentui/react-components';
import { useCallback, useEffect, useRef, useState } from 'react';
import { useAuth } from '../../shell/auth/AuthProvider';
import { useAccess } from '../../shell/auth/roles';
import { t } from '../../shell/i18n/t';
import { useNotify } from '../../shell/notify/Notifications';
import { ConfirmDialog } from '../common/ConfirmDialog';
import { PlanDialog } from '../solutions/PlanDialog';
import {
  breakSession,
  finishSession,
  listSessions,
  sessionStatus,
  type OpenSession,
  type SessionStatus,
} from './gitApi';

/** How often the bar reads the open sessions again (without the host lookup of the checks). */
export const REFRESH_MS = 15000;

const useStyles = makeStyles({
  root: { display: 'flex', flexDirection: 'column', gap: tokens.spacingVerticalXS },
  detail: { display: 'block', color: tokens.colorNeutralForeground2 },
});

const STATES = {
  active: 'git.bar.state.active',
  finishing: 'git.bar.state.finishing',
  cancelling: 'git.bar.state.cancelling',
} as const;

/**
 * The session bar of the web admin (plan X.17c), under the header of every `/manage` page while an open Git edit session exists:
 * for each one the solution, the owner, the start, the queue state and the actions by role: Finish and Cancel for the owner
 * and a System Administrator, Break for a System Administrator. A caller who may not read the sessions (no `prvReadSolution`)
 * or an organization without Git support (403, 404) sees no bar; a transient failure keeps the last sessions shown. Cancel opens the plan dialog.
 */
export function SessionBar() {
  const styles = useStyles();
  const { api } = useAuth();
  const { level } = useAccess();
  const notify = useNotify();
  const [sessions, setSessions] = useState<OpenSession[]>([]);
  const [statuses, setStatuses] = useState<Record<string, SessionStatus | undefined>>({});
  const [me, setMe] = useState<string>();
  const [cancelling, setCancelling] = useState<string>();
  const [breaking, setBreaking] = useState<string>();
  const live = useRef(true);

  const refresh = useCallback(async () => {
    if (!api) return;
    let open: OpenSession[];
    try {
      open = await listSessions(api);
    } catch (e) {
      if (!live.current) return;
      // 403 (no prvReadSolution) or 404 (no Git support): there is nothing to show. A transient failure (5xx, network) keeps the last known sessions.
      const status = (e as { status?: number } | null)?.status;
      if (status === 403 || status === 404) setSessions([]);
      return;
    }
    if (!live.current) return;
    setSessions(open);
    const read = await Promise.all(open.map((s) => sessionStatus(api, s.solution).then((x) => [s.solution, x] as const, () => [s.solution, undefined] as const)));
    if (live.current) setStatuses(Object.fromEntries(read));
  }, [api]);

  useEffect(() => {
    live.current = true;
    void refresh();
    const timer = setInterval(() => void refresh(), REFRESH_MS);
    return () => {
      live.current = false;
      clearInterval(timer);
    };
  }, [refresh]);

  const needMe = sessions.length > 0 && me === undefined;
  useEffect(() => {
    if (!api || !needMe) return;
    let cancelled = false;
    api.get<{ UserId: string }>('WhoAmI').then(
      (w) => !cancelled && setMe(w.UserId.toLowerCase()),
      () => undefined,
    );
    return () => {
      cancelled = true;
    };
  }, [api, needMe]);

  async function run(action: () => Promise<void>, done?: string) {
    try {
      await action();
      if (done) notify.success(done);
    } catch (e) {
      notify.error(e);
    }
    await refresh();
  }

  if (sessions.length === 0) return null;
  const admin = level === 'admin';
  return (
    <div className={styles.root} role="region" aria-label={t('git.bar.label')}>
      {sessions.map((s) => {
        const status = statuses[s.solution];
        const owner = s.owner ?? s.ownerId;
        const mayAct = admin || (me !== undefined && s.ownerId.toLowerCase() === me);
        const open = s.state === 'active';
        const conflicts = status?.conflicts?.length ?? 0;
        return (
          <MessageBar key={s.solution} intent={status?.failed || status?.held ? 'warning' : 'info'}>
            <MessageBarBody>
              {t('git.bar.session', { solution: s.solution, owner, since: new Date(s.startedOn).toLocaleString() })}
              {' · '}
              {t(STATES[s.state as keyof typeof STATES] ?? 'git.bar.state.active')}
              {status && (
                <span className={styles.detail}>
                  {t('git.bar.queue', { pending: status.pending ?? 0, held: status.held ?? 0, failed: status.failed ?? 0 })}
                  {status.lastError ? ` ${t('git.bar.error', { detail: status.lastError })}` : ''}
                  {conflicts > 0 ? ` ${t('git.bar.conflicts', { count: conflicts })}` : ''}
                </span>
              )}
            </MessageBarBody>
            <MessageBarActions>
              {mayAct && open && (
                <>
                  <Button size="small" onClick={() => void run(() => finishSession(api!, s.solution, false), t('git.bar.finishing', { solution: s.solution }))}>
                    {t('git.bar.finish')}
                  </Button>
                  {conflicts > 0 && (
                    <Button size="small" onClick={() => void run(() => finishSession(api!, s.solution, true), t('git.bar.finishing', { solution: s.solution }))}>
                      {t('git.bar.finishConflicts')}
                    </Button>
                  )}
                  <Button size="small" onClick={() => setCancelling(s.solution)}>
                    {t('git.bar.cancel')}
                  </Button>
                </>
              )}
              {admin && (
                <Button size="small" onClick={() => setBreaking(s.solution)}>
                  {t('git.bar.break')}
                </Button>
              )}
            </MessageBarActions>
          </MessageBar>
        );
      })}
      {cancelling && (
        <PlanDialog
          action="cancel"
          solutionName={cancelling}
          labels={{
            title: t('git.cancel.title'),
            intro: t('git.cancel.intro', { solution: cancelling }),
            confirm: t('git.cancel.confirm'),
            done: t('git.cancel.done', { solution: cancelling }),
          }}
          onClose={() => {
            setCancelling(undefined);
            void refresh();
          }}
        />
      )}
      <ConfirmDialog
        open={breaking !== undefined}
        title={t('git.bar.break.title')}
        body={t('git.bar.break.body', { solution: breaking ?? '' })}
        confirmLabel={t('git.bar.break.confirm')}
        cancelLabel={t('common.cancel')}
        onConfirm={() => {
          const solution = breaking!;
          setBreaking(undefined);
          void run(() => breakSession(api!, solution), t('git.bar.broken', { solution }));
        }}
        onCancel={() => setBreaking(undefined)}
      />
    </div>
  );
}

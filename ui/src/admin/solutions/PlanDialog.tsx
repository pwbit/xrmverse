import {
  Button,
  Checkbox,
  Dialog,
  DialogActions,
  DialogBody,
  DialogContent,
  DialogSurface,
  DialogTitle,
  MessageBar,
  MessageBarBody,
  Spinner,
} from '@fluentui/react-components';
import { useEffect, useState } from 'react';
import { useAuth } from '../../shell/auth/AuthProvider';
import { t } from '../../shell/i18n/t';
import { useNotify } from '../../shell/notify/Notifications';
import { cancelPlan, cancelSession, type CancelPlan } from '../git/gitApi';
import { componentTypeLabel } from './componentTypes';

/** The answer of `POST /admin/solutions/{name}/uninstall` and `/promote`. */
export interface SolutionPlan {
  deleted: { type: number; name: string }[];
  kept: { type: number; name: string; reason?: string }[];
  restored: string[];
  /** What a Git session cancel changes back (X.17c): components both the organization and main have, whose definitions differ. Absent for uninstall and promote. */
  changed?: { type: number; name: string }[];
  /** The head of the bound branch a cancel plan was made from (X.17c); sent back with the cancel. */
  mainCommit?: string;
  dataLoss: { table: string; column?: string | null; rows: number }[];
}

export interface PlanDialogLabels {
  title: string;
  intro: string;
  confirm: string;
  done: string;
}

/**
 * Shared body of the Uninstall and Apply upgrade dialogs: fetches the dry-run plan (`dryRun: true`), lists what is deleted,
 * restored and kept, and, when the plan loses data, keeps the confirm button disabled until the data-loss box is ticked.
 * Confirming posts `dropData: true` when data is lost, `false` otherwise, with `expectedDataLoss`: the tables and columns the
 * user saw. Plan drift: the plan may change between this dry run and the confirm (a row written, a column filled). The server
 * plans again under its lock and answers 409 when that plan drops anything not in `expectedDataLoss` (and 400 when it drops
 * data with `dropData: false`); on either, the dialog shows the error and loads the plan again, so the user confirms what
 * is now lost.
 *
 * `action: 'cancel'` (X.17c) is the cancel of a Git edit session: the plan is `GET git/sessions/{solution}/cancel-plan` (with the
 * components it `changed`), the confirm posts the data loss and the `mainCommit` of the plan shown, and a 409 that carries a fresh plan shows it again to be confirmed;
 * any other failure (a 409 without a plan too) is shown as an error and the plan is read again.
 */
export function PlanDialog({
  action,
  solutionName,
  labels,
  onClose,
}: {
  action: 'uninstall' | 'promote' | 'cancel';
  solutionName: string;
  labels: PlanDialogLabels;
  onClose: (changed: boolean) => void;
}) {
  const { api } = useAuth();
  const notify = useNotify();
  // The admin route of uninstall and promote; the cancel of a Git session has its own calls (git/gitApi.ts).
  const path = action === 'cancel' ? undefined : `solutions/${encodeURIComponent(solutionName)}/${action}`;
  const [plan, setPlan] = useState<SolutionPlan>();
  const [error, setError] = useState<string>();
  const [acknowledged, setAcknowledged] = useState(false);
  const [busy, setBusy] = useState(false);

  const [revision, setRevision] = useState(0);

  useEffect(() => {
    if (!api) return;
    let live = true;
    (path === undefined ? cancelPlan(api, solutionName) : api.admin<SolutionPlan>('POST', path, { dropData: false, dryRun: true }))
      .then((p) => live && setPlan(p))
      .catch((e) => live && setError(e instanceof Error ? e.message : String(e)));
    return () => {
      live = false;
    };
  }, [api, path, revision, solutionName]);

  const loss = plan?.dataLoss ?? [];
  async function confirm() {
    if (!api || !plan) return;
    setBusy(true);
    try {
      if (action === 'cancel') {
        const again = await cancelSession(api, solutionName, plan as CancelPlan);
        if (again) {
          // Main moved, or the data loss changed, since the plan was shown: the fresh plan is shown, to be confirmed again.
          setBusy(false);
          setAcknowledged(false);
          setError(undefined);
          setPlan(again.plan);
          notify.error(new Error(again.message));
          return;
        }
        notify.success(labels.done);
        onClose(true);
        return;
      }
      await api.admin<SolutionPlan>('POST', path!, {
        dropData: loss.length > 0,
        dryRun: false,
        expectedDataLoss: loss.map((l) => ({ table: l.table, column: l.column ?? null })),
      });
      notify.success(labels.done);
      onClose(true);
    } catch (e) {
      setBusy(false);
      notify.error(e);
      const status = (e as { status?: number } | null)?.status;
      if (status === 409 || status === 400) {
        // The plan changed since the dry run: show the new one, to be confirmed again.
        setPlan(undefined);
        setAcknowledged(false);
        setRevision((r) => r + 1);
      }
    }
  }

  return (
    <Dialog open onOpenChange={(_, d) => !d.open && !busy && onClose(false)}>
      <DialogSurface>
        <DialogBody>
          <DialogTitle>{labels.title}</DialogTitle>
          <DialogContent>
            <p>{labels.intro}</p>
            {!plan && !error && <Spinner label={t('solutions.plan.loading')} />}
            {error && (
              <MessageBar intent="error">
                <MessageBarBody>{t('solutions.plan.failed', { detail: error })}</MessageBarBody>
              </MessageBar>
            )}
            {plan && (
              <>
                <h4>{t('solutions.plan.deleted', { count: plan.deleted.length })}</h4>
                {plan.deleted.length === 0 ? (
                  <p>{t('solutions.plan.none')}</p>
                ) : (
                  <ul>
                    {plan.deleted.map((d, i) => (
                      <li key={i}>{t('solutions.plan.item', { name: d.name, type: componentTypeLabel(d.type) })}</li>
                    ))}
                  </ul>
                )}
                {plan.changed && (
                  <>
                    <h4>{t('solutions.plan.changed', { count: plan.changed.length })}</h4>
                    {plan.changed.length === 0 ? (
                      <p>{t('solutions.plan.none')}</p>
                    ) : (
                      <ul>
                        {plan.changed.map((c, i) => (
                          <li key={i}>{t('solutions.plan.item', { name: c.name, type: componentTypeLabel(c.type) })}</li>
                        ))}
                      </ul>
                    )}
                  </>
                )}
                <h4>{t(action === 'cancel' ? 'git.cancel.restored' : 'solutions.plan.restored', { count: plan.restored.length })}</h4>
                {plan.restored.length === 0 ? (
                  <p>{t('solutions.plan.none')}</p>
                ) : (
                  <ul>
                    {plan.restored.map((r, i) => (
                      <li key={i}>{r}</li>
                    ))}
                  </ul>
                )}
                <h4>{t('solutions.plan.kept', { count: plan.kept.length })}</h4>
                {plan.kept.length === 0 ? (
                  <p>{t('solutions.plan.none')}</p>
                ) : (
                  <ul>
                    {plan.kept.map((k, i) => (
                      <li key={i}>
                        {t('solutions.plan.keptItem', { name: k.name, type: componentTypeLabel(k.type), reason: k.reason ?? '' })}
                      </li>
                    ))}
                  </ul>
                )}
                {loss.length > 0 && (
                  <>
                    <MessageBar intent="warning">
                      <MessageBarBody>{t('solutions.plan.lossWarning')}</MessageBarBody>
                    </MessageBar>
                    <ul>
                      {loss.map((l, i) => (
                        <li key={i}>
                          {l.column
                            ? t('solutions.plan.lossColumn', { table: l.table, column: l.column, rows: l.rows })
                            : t('solutions.plan.lossTable', { table: l.table, rows: l.rows })}
                        </li>
                      ))}
                    </ul>
                    <Checkbox
                      label={t('solutions.plan.lossAck')}
                      checked={acknowledged}
                      disabled={busy}
                      onChange={(_, d) => setAcknowledged(d.checked === true)}
                    />
                  </>
                )}
              </>
            )}
          </DialogContent>
          <DialogActions>
            <Button appearance="secondary" disabled={busy} onClick={() => onClose(false)}>
              {t('common.cancel')}
            </Button>
            <Button appearance="primary" disabled={!plan || busy || (loss.length > 0 && !acknowledged)} onClick={() => void confirm()}>
              {labels.confirm}
            </Button>
          </DialogActions>
        </DialogBody>
      </DialogSurface>
    </Dialog>
  );
}

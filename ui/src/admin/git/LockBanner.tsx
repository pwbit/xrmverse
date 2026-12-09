import { MessageBar, MessageBarBody } from '@fluentui/react-components';
import { t } from '../../shell/i18n/t';
import type { LockInfo } from './gitApi';

/** The banner of a designer that is read-only because another user's Git edit session locks the component. */
export function LockBanner({ lock }: { lock: LockInfo & { readOnly: boolean } }) {
  if (!lock.readOnly) return null;
  return (
    <MessageBar intent="warning">
      <MessageBarBody>{t('git.lock.banner', { solution: lock.solution ?? '', owner: lock.owner ?? '' })}</MessageBarBody>
    </MessageBar>
  );
}

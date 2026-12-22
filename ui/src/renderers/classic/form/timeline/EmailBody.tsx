import { Spinner } from '@fluentui/react-components';
import { useEffect, useState, type ReactNode } from 'react';
import { useCidResolver } from '../../../../apps/email/cidResolver';
import { RichTextView } from '../../../../richtext/RichTextView';
import { useAuth } from '../../../../shell/auth/AuthProvider';
import { t } from '../../../../shell/i18n/t';

/**
 * The body of an expanded email, rendered. The timeline reads `activitypointer.description`, which holds only the first
 * 2000 characters of the body (possibly cut HTML), so the whole one is read from the email; `fallback` shows when it cannot.
 */
export function EmailBody({ id, fallback }: { id: string; fallback: ReactNode }) {
  const { api } = useAuth();
  const resolveCid = useCidResolver(id);
  // null: it cannot be read.
  const [body, setBody] = useState<string | null>();

  useEffect(() => {
    if (!api) return;
    let live = true;
    api.get<{ description?: string | null }>(`emails(${id})?$select=description`).then(
      (email) => live && setBody(email.description ?? ''),
      (e: unknown) => {
        console.warn(`Timeline: the body of email ${id} cannot be read: ${e instanceof Error ? e.message : String(e)}`);
        if (live) setBody(null);
      },
    );
    return () => {
      live = false;
    };
  }, [api, id]);

  if (body === undefined) return <Spinner size="tiny" label={t('common.loading')} />;
  if (body === null) return <>{fallback}</>;
  return <RichTextView value={body} resolveCid={resolveCid} />;
}

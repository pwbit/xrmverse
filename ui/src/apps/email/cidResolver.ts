import { useCallback, useEffect, useState } from 'react';
import { useAuth } from '../../shell/auth/AuthProvider';
import { downloadAttachment, listInlineImages } from './attachments';

const NONE: ReadonlyMap<string, string> = new Map();

/** A content id as it is compared: no angle brackets, the escapes of a `cid:` URL decoded. */
function normalize(cid: string): string {
  let id = cid;
  try {
    id = decodeURIComponent(cid);
  } catch {
    // A lone `%` is part of the id.
  }
  return id.trim().replace(/^<|>$/g, '');
}

/**
 * The resolver of the `cid:` references in the body of the email: the content id of an inline image to a blob URL of that
 * attachment. It stays the same function until the images are read; the URLs are revoked with the component.
 */
export function useCidResolver(emailId: string | undefined): (cid: string) => string | undefined {
  const { api } = useAuth();
  const [urls, setUrls] = useState(NONE);

  useEffect(() => {
    if (!api || !emailId) return;
    let live = true;
    const created: string[] = [];
    void (async () => {
      const images = await listInlineImages(api, emailId);
      const found = new Map<string, string>();
      // An image that cannot be read stays broken; the others show.
      await Promise.allSettled(
        images.map(async ({ id, contentId }) => {
          const { blob } = await downloadAttachment(api, id);
          if (!live) return;
          const url = URL.createObjectURL(blob);
          created.push(url);
          found.set(normalize(contentId), url);
        }),
      );
      if (live && found.size > 0) setUrls(found);
    })().catch((e: unknown) => console.warn(`The inline images of email ${emailId} cannot be read: ${e instanceof Error ? e.message : String(e)}`));
    return () => {
      live = false;
      created.forEach((url) => URL.revokeObjectURL(url));
      setUrls(NONE);
    };
  }, [api, emailId]);

  return useCallback((cid: string) => urls.get(normalize(cid)), [urls]);
}

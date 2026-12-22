import { Button, makeStyles, MessageBar, MessageBarActions, MessageBarBody, tokens } from '@fluentui/react-components';
import { useLayoutEffect, useMemo, useRef, useState } from 'react';
import { t } from '../shell/i18n/t';
import { isHtml, sanitizeToFragment } from './safeHtml';
import { PAGE_BACKGROUND, PAGE_TEXT } from './textColors';

// `contain: content` (layout and paint containment) keeps whatever the message positions or overflows inside its own box.
// The weight is set: the theme's is 300, from which `bolder` (<b>) reaches only 400.
const STYLES = `
:host { display: block; contain: content; min-width: 0; font-weight: normal; }
div { overflow: auto; overflow-wrap: break-word; }
img { max-width: 100%; }
`;

const useStyles = makeStyles({
  root: { display: 'flex', flexDirection: 'column', rowGap: tokens.spacingVerticalS, minWidth: 0 },
});

export interface RichTextViewProps {
  value: string;
  /** The URL that shows the inline attachment with this content id; keep the function stable between renders. */
  resolveCid?: (cid: string) => string | undefined;
}

/** A rich text value, read only: HTML sanitized inside a shadow root, plain text with its line breaks. */
export function RichTextView({ value, resolveCid }: RichTextViewProps) {
  const styles = useStyles();
  const host = useRef<HTMLDivElement>(null);
  // The value whose remote images the user asked for: another value starts blocked again.
  const [shown, setShown] = useState<string>();
  const allowRemote = shown === value;
  const rich = useMemo(() => isHtml(value), [value]);
  const content = useMemo(
    () => (rich ? sanitizeToFragment(value, { allowRemote, resolveCid }) : { fragment: undefined, blockedRemote: 0 }),
    [rich, value, allowRemote, resolveCid],
  );

  useLayoutEffect(() => {
    const element = host.current!;
    const root = element.shadowRoot ?? element.attachShadow({ mode: 'open' });
    const style = document.createElement('style');
    style.textContent = STYLES;
    const body = document.createElement('div');
    if (content.fragment === undefined) {
      body.style.whiteSpace = 'pre-wrap';
      body.textContent = value;
    } else {
      // Messages are written for a white page: their colours would be unreadable on a dark theme.
      body.style.backgroundColor = PAGE_BACKGROUND;
      body.style.color = PAGE_TEXT;
      // A copy: the effect can run twice for one result.
      body.append(content.fragment.cloneNode(true));
    }
    root.replaceChildren(style, body);
  }, [content.fragment, value]);

  return (
    <div className={styles.root}>
      {content.blockedRemote > 0 && (
        <MessageBar>
          <MessageBarBody>{t('richtext.imagesBlocked')}</MessageBarBody>
          <MessageBarActions>
            <Button onClick={() => setShown(value)}>{t('richtext.showImages')}</Button>
          </MessageBarActions>
        </MessageBar>
      )}
      <div ref={host} data-testid="richtext" />
    </div>
  );
}

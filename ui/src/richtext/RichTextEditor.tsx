import { makeStyles, mergeClasses, Textarea, tokens } from '@fluentui/react-components';
import { useEffect, useRef, useState, type DragEvent, type FocusEvent } from 'react';
import { exportContent, Editor } from 'roosterjs-content-model-core';
import { createDomToModelContext, domToContentModel } from 'roosterjs-content-model-dom';
import { AutoFormatPlugin, EditPlugin, PastePlugin, ShortcutPlugin } from 'roosterjs-content-model-plugins';
import type { EditorPlugin, IEditor, PluginEvent } from 'roosterjs-content-model-types';
import { RichTextToolbar } from './RichTextToolbar';
import { isHtml, sanitizeHtml } from './safeHtml';
import { PAGE_BACKGROUND, PAGE_TEXT } from './textColors';

/** While the user types, the value follows at most this often (a save or an auto-save reads it from the form). */
const EMIT_INTERVAL_MS = 500;
/**
 * A large body takes too long to export and sanitize while the user types: it is reported only when focus leaves, when the
 * editor goes away, or when the form asks for it (`onDirty`).
 */
const LARGE_BODY_LENGTH = 200 * 1024;

const useStyles = makeStyles({
  root: {
    display: 'flex',
    flexDirection: 'column',
    minWidth: 0,
    border: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke1}`,
    borderRadius: tokens.borderRadiusMedium,
  },
  // Messages are written for a white page, as in the read-only view. `contain` keeps what the message positions inside.
  body: {
    backgroundColor: PAGE_BACKGROUND,
    color: PAGE_TEXT,
    // The theme's regular weight is 300, from which `bolder` (<b>) reaches only 400.
    fontWeight: 'normal',
    contain: 'content',
    overflow: 'auto',
    overflowWrap: 'break-word',
    padding: tokens.spacingHorizontalS,
    minHeight: '10em',
    maxHeight: '32em',
    '& img': { maxWidth: '100%' },
  },
  source: { width: '100%', '& textarea': { fontFamily: tokens.fontFamilyMonospace, minHeight: '10em', maxHeight: '32em' } },
  hidden: { display: 'none' },
});

const parseBody = (html: string): HTMLElement => new DOMParser().parseFromString(html, 'text/html').body;

const escapeHtml = (text: string): string => text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');

/** A plain text value as one paragraph per line, its runs of spaces kept. */
function textToHtml(text: string): string {
  if (!text) return '';
  return text
    .split(/\r\n|\r|\n/)
    .map((line) => `<div>${escapeHtml(line).replace(/^ | (?= )/g, '&nbsp;') || '<br>'}</div>`)
    .join('');
}

/** The value as HTML to show in the source view. */
const sourceOf = (value: string): string => (isHtml(value) ? value : textToHtml(value));

/**
 * The editor's content as the value. Remote images were loaded without their `src` (safeHtml); it is given back here. The
 * `cid:` references are never resolved in the editor, so they come out as they went in.
 */
function contentOf(editor: IEditor): string {
  const body = parseBody(exportContent(editor, 'HTML'));
  for (const img of body.querySelectorAll('img[data-blocked-src]')) img.setAttribute('src', img.getAttribute('data-blocked-src')!);
  if (!body.textContent?.trim() && !body.querySelector('img, table, hr, li')) return '';
  return sanitizeHtml(body.innerHTML, { allowRemote: true }).html;
}

/** Sanitizes what is about to be pasted, after the paste plugin has had its say. */
const sanitizePaste: EditorPlugin = {
  getName: () => 'SanitizePaste',
  initialize: () => {},
  dispose: () => {},
  onPluginEvent(event: PluginEvent) {
    if (event.eventType !== 'beforePaste') return;
    // An inert document: nothing loads while the fragment is turned back into text.
    const holder = document.implementation.createHTMLDocument('').createElement('div');
    holder.append(holder.ownerDocument.importNode(event.fragment, true));
    // Content copied from this editor has its remote images without `src`: given back, to be blocked again.
    for (const img of holder.querySelectorAll('img[data-blocked-src]')) img.setAttribute('src', img.getAttribute('data-blocked-src')!);
    const clean = sanitizeHtml(holder.innerHTML, { allowRemote: false }).html;
    event.fragment.replaceChildren(...parseBody(clean).childNodes);
  },
};

function createEditor(element: HTMLDivElement, value: string, onContentChange: () => void): Editor {
  const html = isHtml(value) ? sanitizeHtml(value, { allowRemote: false }).html : textToHtml(value);
  const watch: EditorPlugin = {
    getName: () => 'WatchContent',
    initialize: () => {},
    dispose: () => {},
    onPluginEvent(event) {
      if (event.eventType === 'input' || event.eventType === 'contentChanged' || event.eventType === 'compositionEnd') onContentChange();
    },
  };
  element.replaceChildren();
  return new Editor(element, {
    initialModel: domToContentModel(parseBody(html), createDomToModelContext()),
    // Tab is left to the browser, so the keyboard can leave the editor.
    plugins: [new PastePlugin(), sanitizePaste, new EditPlugin({ handleTabKey: false }), new AutoFormatPlugin({ autoBullet: true, autoNumbering: true }), new ShortcutPlugin(), watch],
  });
}

export interface RichTextEditorProps {
  value: string;
  /** The HTML of the body, `''` when it is empty: while the user types, and when focus leaves. */
  onChange: (html: string) => void;
  /** A large body changed and is not reported yet; `flush` reports it (before a save). */
  onDirty?: (flush: () => void) => void;
  disabled: boolean;
  ariaLabel: string;
}

/**
 * A rich text value being edited (RoosterJS). The value is reported only after the user changed something, so a message that
 * is only looked at keeps its stored HTML.
 */
export function RichTextEditor({ value, onChange, onDirty, disabled, ariaLabel }: RichTextEditorProps) {
  const styles = useStyles();
  const element = useRef<HTMLDivElement>(null);
  const editor = useRef<Editor>();
  /** The value the editor shows: what was loaded or last reported. */
  const shown = useRef<string>();
  const changed = useRef(false);
  const timer = useRef<number>();
  const onChangeRef = useRef(onChange);
  onChangeRef.current = onChange;
  const onDirtyRef = useRef(onDirty);
  onDirtyRef.current = onDirty;
  /** The text of the source view not reported yet (a large body). */
  const pendingSource = useRef<string>();
  // The text of the HTML source view; undefined while the rich view shows.
  const [source, setSource] = useState<string>();
  const sourceEdited = useRef(false);
  const draggingOwnContent = useRef(false);

  const report = (next: string) => {
    shown.current = next;
    onChangeRef.current(next);
  };

  const flush = () => {
    if (!changed.current || !editor.current) return;
    changed.current = false;
    const text = pendingSource.current;
    pendingSource.current = undefined;
    // In the source view the text is the content: the hidden editor is behind it.
    report(text === undefined ? contentOf(editor.current) : sanitizeHtml(text, { allowRemote: true }).html);
  };

  const isLarge = (body: string | undefined) => (body?.length ?? 0) > LARGE_BODY_LENGTH;

  /** Marks a change of a large body; the form hears of the first one since the last report. */
  const markUnreported = () => {
    const first = !changed.current;
    changed.current = true;
    if (first) onDirtyRef.current?.(flush);
  };

  const stopTimer = () => {
    window.clearTimeout(timer.current);
    timer.current = undefined;
  };

  // Not inside the editor's own event: its content is read once the operation that raised it is over.
  const schedule = (delay: number) => {
    timer.current = window.setTimeout(() => {
      timer.current = undefined;
      if (!changed.current) return;
      flush();
      if (!isLarge(shown.current)) schedule(EMIT_INTERVAL_MS);
    }, delay);
  };

  const contentChanged = () => {
    if (isLarge(shown.current)) {
      stopTimer();
      markUnreported();
      return;
    }
    changed.current = true;
    if (timer.current === undefined) schedule(0);
  };

  const load = (next: string) => {
    stopTimer();
    changed.current = false;
    pendingSource.current = undefined;
    shown.current = next;
    editor.current?.dispose();
    editor.current = createEditor(element.current!, next, contentChanged);
    element.current!.setAttribute('contenteditable', String(!disabled));
  };

  useEffect(
    () => () => {
      stopTimer();
      // Removed without a blur (a tab change): what was not reported yet is.
      flush();
      editor.current?.dispose();
      editor.current = undefined;
    },
    // `flush` reads refs only.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [],
  );

  // A value that did not come from this editor (a reload after a save, a script's setValue) replaces the content.
  useEffect(() => {
    if (editor.current && value === shown.current) return;
    load(value);
    setSource((s) => (s === undefined ? s : sourceOf(value)));
    // Only the value: `load` reads the rest as it is now.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [value]);

  useEffect(() => {
    element.current!.setAttribute('contenteditable', String(!disabled));
  }, [disabled]);

  const toggleSource = () => {
    if (source === undefined) {
      flush();
      sourceEdited.current = false;
      setSource(sourceOf(shown.current ?? ''));
    } else {
      flush();
      if (sourceEdited.current) load(shown.current ?? '');
      setSource(undefined);
    }
  };

  const editSource = (text: string) => {
    sourceEdited.current = true;
    setSource(text);
    if (isLarge(text)) {
      pendingSource.current = text;
      markUnreported();
      return;
    }
    pendingSource.current = undefined;
    changed.current = false;
    report(sanitizeHtml(text, { allowRemote: true }).html);
  };

  const left = (e: FocusEvent) => {
    if (!e.currentTarget.contains(e.relatedTarget)) flush();
  };

  // Only moving the editor's own content: a drop from elsewhere would bypass the paste sanitizing.
  const drop = (e: DragEvent) => {
    if (!draggingOwnContent.current) e.preventDefault();
    // A moved node is detached, so its `dragend` may never reach here.
    draggingOwnContent.current = false;
  };

  return (
    <div className={styles.root} onBlur={left}>
      <RichTextToolbar editor={() => editor.current} disabled={disabled} source={source !== undefined} onToggleSource={toggleSource} />
      <div
        ref={element}
        className={mergeClasses(styles.body, source !== undefined && styles.hidden)}
        role={source === undefined ? 'textbox' : undefined}
        aria-label={source === undefined ? ariaLabel : undefined}
        aria-multiline={source === undefined ? true : undefined}
        aria-disabled={disabled || undefined}
        tabIndex={0}
        onDragStart={() => (draggingOwnContent.current = true)}
        onDragEnd={() => (draggingOwnContent.current = false)}
        onDrop={drop}
      />
      {source !== undefined && (
        <Textarea className={styles.source} aria-label={ariaLabel} resize="vertical" value={source} disabled={disabled} onChange={(_, d) => editSource(d.value)} />
      )}
    </div>
  );
}

import {
  Button, Dialog, DialogActions, DialogBody, DialogContent, DialogSurface, DialogTitle, Field, Input, Menu, MenuItem, MenuList,
  MenuPopover, MenuTrigger, tokens, Toolbar, ToolbarButton, ToolbarDivider, ToolbarToggleButton, Tooltip,
} from '@fluentui/react-components';
import {
  ClearFormattingRegular, CodeRegular, LinkRegular, TextAlignCenterRegular, TextAlignLeftRegular, TextAlignRightRegular,
  TextBoldRegular, TextBulletListLtrRegular, TextColorRegular, TextFontSizeRegular, TextIndentDecreaseLtrRegular,
  TextIndentIncreaseLtrRegular, TextItalicRegular, TextNumberListLtrRegular, TextUnderlineRegular,
} from '@fluentui/react-icons';
import { useState, type FormEvent, type ReactElement } from 'react';
import {
  clearFormat, insertLink, removeLink, setAlignment, setFontSize, setIndentation, setTextColor, toggleBold, toggleBullet,
  toggleItalic, toggleNumbering, toggleUnderline,
} from 'roosterjs-content-model-api';
import type { IEditor } from 'roosterjs-content-model-types';
import { t } from '../shell/i18n/t';
import { TEXT_COLORS } from './textColors';

type MessageKey = Parameters<typeof t>[0];

const FONT_SIZES = ['8pt', '10pt', '11pt', '12pt', '14pt', '18pt', '24pt', '36pt'];

/** The address as typed, with `https://` when it names no scheme; undefined for a scheme that is not allowed. */
function linkUrl(typed: string): string | undefined {
  const url = typed.trim();
  if (!url) return undefined;
  if (/^[a-z][a-z0-9+.-]*:/i.test(url)) return /^(https?|mailto|tel):/i.test(url) ? url : undefined;
  return `https://${url}`;
}

export interface RichTextToolbarProps {
  editor: () => IEditor | undefined;
  disabled: boolean;
  /** The HTML source shows: only its toggle works. */
  source: boolean;
  onToggleSource: () => void;
}

export function RichTextToolbar({ editor, disabled, source, onToggleSource }: RichTextToolbarProps) {
  // The typed address while the link dialog is open.
  const [url, setUrl] = useState<string>();
  const off = disabled || source;
  const format = (apply: (e: IEditor) => void) => {
    const e = editor();
    if (e) apply(e);
  };

  const button = (label: MessageKey, icon: ReactElement, apply: (e: IEditor) => void) => (
    <Tooltip content={t(label)} relationship="label">
      <ToolbarButton icon={icon} disabled={off} onClick={() => format(apply)} />
    </Tooltip>
  );

  const menu = (label: MessageKey, icon: ReactElement, items: ReactElement[]) => (
    <Menu>
      <MenuTrigger disableButtonEnhancement>
        <Tooltip content={t(label)} relationship="label">
          <ToolbarButton icon={icon} disabled={off} />
        </Tooltip>
      </MenuTrigger>
      <MenuPopover>
        <MenuList>{items}</MenuList>
      </MenuPopover>
    </Menu>
  );

  const submitLink = (event: FormEvent) => {
    event.preventDefault();
    // The dialog is portalled, but React still bubbles the event to the form around the editor.
    event.stopPropagation();
    const target = linkUrl(url ?? '');
    if (!target) return;
    setUrl(undefined);
    format((e) => insertLink(e, target));
  };
  const invalid = !!url?.trim() && !linkUrl(url);

  return (
    <>
      {/* A click keeps the selection and the focus in the editor. */}
      <Toolbar
        aria-label={t('richtext.toolbar')}
        size="small"
        checkedValues={{ view: source ? ['source'] : [] }}
        onCheckedValueChange={onToggleSource}
        onMouseDown={(e) => e.preventDefault()}
        style={{ flexWrap: 'wrap', borderBottom: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}` }}
      >
        {button('richtext.bold', <TextBoldRegular />, toggleBold)}
        {button('richtext.italic', <TextItalicRegular />, toggleItalic)}
        {button('richtext.underline', <TextUnderlineRegular />, toggleUnderline)}
        {menu(
          'richtext.fontSize',
          <TextFontSizeRegular />,
          FONT_SIZES.map((size) => (
            <MenuItem key={size} onClick={() => format((e) => setFontSize(e, size))}>
              {size}
            </MenuItem>
          )),
        )}
        {menu(
          'richtext.textColor',
          <TextColorRegular />,
          TEXT_COLORS.map(([label, color]) => (
            <MenuItem
              key={color}
              icon={<span style={{ display: 'block', width: '1em', height: '1em', backgroundColor: color }} />}
              onClick={() => format((e) => setTextColor(e, color))}
            >
              {t(label)}
            </MenuItem>
          )),
        )}
        <ToolbarDivider />
        {button('richtext.bulletedList', <TextBulletListLtrRegular />, toggleBullet)}
        {button('richtext.numberedList', <TextNumberListLtrRegular />, toggleNumbering)}
        {button('richtext.indent', <TextIndentIncreaseLtrRegular />, (e) => setIndentation(e, 'indent'))}
        {button('richtext.outdent', <TextIndentDecreaseLtrRegular />, (e) => setIndentation(e, 'outdent'))}
        <ToolbarDivider />
        {button('richtext.alignLeft', <TextAlignLeftRegular />, (e) => setAlignment(e, 'left'))}
        {button('richtext.alignCenter', <TextAlignCenterRegular />, (e) => setAlignment(e, 'center'))}
        {button('richtext.alignRight', <TextAlignRightRegular />, (e) => setAlignment(e, 'right'))}
        <ToolbarDivider />
        {button('richtext.link', <LinkRegular />, () => setUrl(''))}
        {button('richtext.clearFormatting', <ClearFormattingRegular />, clearFormat)}
        <Tooltip content={t('richtext.source')} relationship="label">
          <ToolbarToggleButton name="view" value="source" icon={<CodeRegular />} disabled={disabled} />
        </Tooltip>
      </Toolbar>
      <Dialog open={url !== undefined} onOpenChange={(_, d) => !d.open && setUrl(undefined)}>
        <DialogSurface>
          <form onSubmit={submitLink}>
            <DialogBody>
              <DialogTitle>{t('richtext.link')}</DialogTitle>
              <DialogContent>
                <Field label={t('richtext.linkUrl')} validationMessage={invalid ? t('richtext.linkInvalid') : undefined}>
                  <Input value={url ?? ''} onChange={(_, d) => setUrl(d.value)} />
                </Field>
              </DialogContent>
              <DialogActions>
                <Button type="submit" appearance="primary" disabled={!url?.trim() || invalid}>
                  {t('richtext.linkApply')}
                </Button>
                <Button
                  onClick={() => {
                    setUrl(undefined);
                    format(removeLink);
                  }}
                >
                  {t('richtext.linkRemove')}
                </Button>
                <Button onClick={() => setUrl(undefined)}>{t('common.cancel')}</Button>
              </DialogActions>
            </DialogBody>
          </form>
        </DialogSurface>
      </Dialog>
    </>
  );
}

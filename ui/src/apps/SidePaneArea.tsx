import { Badge, Button, makeStyles, MessageBar, MessageBarBody, mergeClasses, Spinner, Text, tokens, Tooltip } from '@fluentui/react-components';
import { ChevronLeftRegular, PanelRightRegular, ChevronRightRegular, DismissRegular } from '@fluentui/react-icons';
import { useEffect, useLayoutEffect, useState, useSyncExternalStore } from 'react';
import { isWebResourceName, webResourceSrc, webResourceUrl } from '../client-api/scriptHost';
import { useWebResourceCheck } from '../client-api/useWebResourceCheck';
import type { PaneSnapshotItem, SidePaneStore } from '../client-api/xrmverse/sidePanes';
import { t } from '../shell/i18n/t';
import { NARROW, useMediaQuery } from '../shell/layout/useMediaQuery';

const STRIP_WIDTH = 40;
const MIN_WIDTH = 300;
/** Space that stays for the main area when a pane is drawn beside it. */
const MAIN_RESERVE = 320;

/**
 * The drawn width of a pane: `max(300, min(width, viewport - 320 - used))`, where `used` is the width already taken by the
 * panes drawn on its right (for a docked pane: the selected pane and the docked panes between them).
 */
export const drawnWidth = (width: number, viewport: number, used = 0): number =>
  Math.max(MIN_WIDTH, Math.min(width, viewport - MAIN_RESERVE - used));

const useStyles = makeStyles({
  // Sticky at the top of the viewport while the page scrolls; its height is set by `useFitViewport`. Also the containing block
  // of the narrow overlay.
  root: {
    display: 'flex',
    flexShrink: 0,
    position: 'sticky',
    top: 0,
    alignSelf: 'flex-start',
    backgroundColor: tokens.colorNeutralBackground1,
  },
  strip: {
    display: 'flex',
    flexDirection: 'column',
    alignItems: 'center',
    rowGap: tokens.spacingVerticalXS,
    width: `${STRIP_WIDTH}px`,
    flexShrink: 0,
    paddingTop: tokens.spacingVerticalS,
    borderLeft: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
    backgroundColor: tokens.colorNeutralBackground2,
  },
  tab: { position: 'relative', minWidth: 0 },
  tabSelected: { backgroundColor: tokens.colorNeutralBackground1Selected },
  tabImage: { width: '20px', height: '20px' },
  badge: { position: 'absolute', top: '2px', right: '2px' },
  content: {
    display: 'flex',
    flexDirection: 'column',
    minWidth: 0,
    minHeight: 0,
    overflow: 'hidden',
    borderLeft: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
    backgroundColor: tokens.colorNeutralBackground1,
    color: tokens.colorNeutralForeground1,
  },
  overlay: { position: 'absolute', top: 0, bottom: 0, zIndex: 1, boxShadow: tokens.shadow16 },
  gone: { display: 'none' },
  header: {
    display: 'flex',
    alignItems: 'center',
    columnGap: tokens.spacingHorizontalS,
    padding: `${tokens.spacingVerticalXS} ${tokens.spacingHorizontalS}`,
    borderBottom: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
  },
  title: { flexGrow: 1, fontWeight: tokens.fontWeightSemibold },
  // Fills the pane's height (not the page's): it grows from a zero basis inside the pane's column.
  frame: { display: 'block', flexGrow: 1, flexBasis: 0, minHeight: 0, border: 'none', width: '100%' },
});

/**
 * The web resource check of a pane's content, which settles the pending `navigate`: it resolves when the check is ready and
 * rejects with the failure, which the pane also shows. The current `contentKey` guards against a superseded navigate.
 */
function usePaneCheck(store: SidePaneStore, pane: PaneSnapshotItem) {
  const content = pane.content;
  const name = content?.webresourceName;
  const valid = name !== undefined && isWebResourceName(name);
  const src = valid ? webResourceSrc(name, content?.data !== undefined ? { data: content.data } : {}) : undefined;
  const check = useWebResourceCheck(src);
  const { paneId, contentKey } = pane;
  const failure =
    name === undefined
      ? undefined
      : !valid
        ? t('webresource.invalidName', { name })
        : check.status === 'missing'
          ? t('webresource.notFound', { name })
          : check.status === 'error'
            ? t('apps.error', { detail: check.detail })
            : undefined;
  const ready = valid && check.status === 'ready';
  useEffect(() => {
    if (failure !== undefined) store.setPaneError(paneId, contentKey, failure);
    else if (ready) store.markPaneLoaded(paneId, contentKey);
  }, [store, paneId, contentKey, failure, ready]);
  return { name, src, failure, ready, contentKey };
}

/** A pane whose content is not mounted (not shown, or hidden): only the check runs, so its `navigate` still settles. */
function PaneCheck({ store, pane }: { store: SidePaneStore; pane: PaneSnapshotItem }) {
  usePaneCheck(store, pane);
  return null;
}

function PaneFrame({ store, pane }: { store: SidePaneStore; pane: PaneSnapshotItem }) {
  const styles = useStyles();
  const { name, src, failure, ready, contentKey } = usePaneCheck(store, pane);
  if (name === undefined) return null;
  if (failure !== undefined) {
    return (
      <MessageBar intent="warning">
        <MessageBarBody>{failure}</MessageBarBody>
      </MessageBar>
    );
  }
  if (!ready) return <Spinner label={t('common.loading')} />;
  // Same origin, like a web resource page: `parent.Xrm` and `parent.XrmVerse` are reachable.
  return <iframe key={contentKey} className={styles.frame} src={src} title={t('xrm.webResource.frame', { name })} />;
}

function PaneBadge({ badge, className }: { badge: PaneSnapshotItem['badge']; className: string }) {
  if (badge === false) return null;
  if (badge === true) return <Badge className={className} size="extra-small" color="danger" aria-label={t('apps.sidePanes.badgeDot')} />;
  return (
    <Badge className={className} size="small" color="danger" aria-label={t('apps.sidePanes.badge', { count: badge })}>
      {badge}
    </Badge>
  );
}

/**
 * Sets the sticky area's height to the viewport below its top: below the header while the page is at the top, the whole
 * viewport once it sticks. Set on the element directly, so scrolling does not re-render the panes.
 */
function useFitViewport(el: HTMLElement | null) {
  useLayoutEffect(() => {
    if (!el) return;
    const fit = () => {
      const top = Math.max(0, el.getBoundingClientRect().top);
      el.style.height = `${Math.max(0, window.innerHeight - top)}px`;
    };
    fit();
    window.addEventListener('scroll', fit, { passive: true });
    window.addEventListener('resize', fit);
    // Content above the area (a notification bar) moves it without a scroll.
    const observer = typeof ResizeObserver === 'undefined' ? undefined : new ResizeObserver(fit);
    observer?.observe(document.body);
    return () => {
      window.removeEventListener('scroll', fit);
      window.removeEventListener('resize', fit);
      observer?.disconnect();
    };
  }, [el]);
}

/**
 * The side pane area on the right of the main area: a tab strip (one icon per visible pane that is not docked), the selected
 * pane, and on its left the docked panes, which stay drawn while the strip is collapsed. Without visible panes nothing is
 * drawn. Under the narrow breakpoint an expanded pane overlays the main area instead of shrinking it; a docked pane overlays
 * it only while no pane is expanded.
 */
export function SidePaneArea({ store }: { store: SidePaneStore }) {
  const styles = useStyles();
  const snap = useSyncExternalStore(store.subscribe, store.snapshot);
  const narrow = useMediaQuery(NARROW);
  const [viewport, setViewport] = useState(() => window.innerWidth);
  useEffect(() => {
    const onResize = () => setViewport(window.innerWidth);
    window.addEventListener('resize', onResize);
    onResize();
    return () => window.removeEventListener('resize', onResize);
  }, []);
  const [root, setRoot] = useState<HTMLDivElement | null>(null);
  useFitViewport(root);
  const visible = snap.panes.filter((p) => !p.hidden);
  const tabs = visible.filter((p) => !p.docked);
  const expanded = snap.state === 1;
  const selected = tabs.find((p) => p.paneId === snap.selectedId);
  const shownId = expanded ? selected?.paneId : undefined;
  // Content mounts only for the shown pane, a docked pane, or with `alwaysRender` (which survives another selection and a
  // collapse); a hidden pane mounts nothing.
  const mounted = (p: PaneSnapshotItem) => !p.hidden && (p.paneId === shownId || p.docked || p.alwaysRender);
  // A docked pane shows whatever the strip state; on a narrow screen only while no pane is expanded over the main area.
  const isShown = (p: PaneSnapshotItem) => (p.docked ? !narrow || shownId === undefined : p.paneId === shownId);
  const stripWidth = tabs.length > 0 ? STRIP_WIDTH : 0;
  // Widths laid out from the right: the selected pane first, then the docked panes, nearest first.
  const widths = new Map<string, number>();
  if (!narrow) {
    let used = 0;
    if (selected && shownId !== undefined) {
      used = drawnWidth(selected.width, viewport);
      widths.set(selected.paneId, used);
    }
    for (const p of [...visible].reverse()) {
      if (!p.docked) continue;
      const w = drawnWidth(p.width, viewport, used);
      widths.set(p.paneId, w);
      used += w;
    }
  }
  // The panes with content that is not mounted still run the web resource check, so their `navigate` settles.
  const checks = snap.panes
    .filter((p) => p.content !== undefined && !mounted(p))
    .map((p) => <PaneCheck key={`${p.paneId}|${p.contentKey}`} store={store} pane={p} />);
  if (visible.length === 0) return <>{checks}</>;
  return (
    <div ref={setRoot} className={styles.root} role="region" aria-label={t('apps.sidePanes.label')}>
      {checks}
      {/* Docked panes first, so they are drawn left of the selected pane. */}
      {[...snap.panes.filter((p) => p.docked), ...snap.panes.filter((p) => !p.docked)].map((p) => {
        const shown = isShown(p);
        if (!mounted(p)) return null;
        const width = narrow ? viewport - stripWidth : (widths.get(p.paneId) ?? drawnWidth(p.width, viewport));
        return (
          <div
            key={p.paneId}
            data-pane-id={p.paneId}
            data-docked={p.docked || undefined}
            className={mergeClasses(styles.content, narrow && styles.overlay, !shown && styles.gone)}
            style={narrow ? { width: `${width}px`, right: `${stripWidth}px` } : { width: `${width}px` }}
          >
            {!p.hideHeader && (
              <div className={styles.header}>
                <Text className={styles.title}>{p.title}</Text>
                {p.canClose && (
                  <Button
                    appearance="subtle"
                    size="small"
                    icon={<DismissRegular />}
                    aria-label={t('apps.sidePanes.close')}
                    onClick={() => store.api.getPane(p.paneId)?.close()}
                  />
                )}
              </div>
            )}
            <PaneFrame store={store} pane={p} />
          </div>
        );
      })}
      {tabs.length > 0 && (
        <div className={styles.strip}>
          <Button
            appearance="subtle"
            size="small"
            icon={expanded ? <ChevronRightRegular /> : <ChevronLeftRegular />}
            aria-label={expanded ? t('apps.sidePanes.collapse') : t('apps.sidePanes.expand')}
            aria-expanded={expanded}
            onClick={() => {
              store.api.state = expanded ? 0 : 1;
            }}
          />
          {tabs.map((p) => (
            <Tooltip key={p.paneId} content={p.title} relationship="label" positioning="before">
              <Button
                appearance="subtle"
                size="small"
                className={mergeClasses(styles.tab, expanded && p.paneId === selected?.paneId && styles.tabSelected)}
                aria-pressed={expanded && p.paneId === selected?.paneId}
                icon={
                  p.imageSrc ? <img className={styles.tabImage} src={webResourceUrl(p.imageSrc.slice('WebResources/'.length))} alt="" /> : <PanelRightRegular />
                }
                onClick={() => store.api.getPane(p.paneId)?.select()}
              >
                <PaneBadge badge={p.badge} className={styles.badge} />
              </Button>
            </Tooltip>
          ))}
        </div>
      )}
    </div>
  );
}

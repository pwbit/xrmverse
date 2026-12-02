/**
 * The script host: a hidden same-origin `about:blank` IFrame that holds one form's libraries. Its own window keeps the
 * libraries' globals off the shell, and removing the IFrame ends their timers and listeners (the form was left). As in
 * Dataverse, a library is loaded once per page: the form's event handlers and its command bar rules and actions share one
 * host, so a library both use is one instance with one set of globals (see {@link ScriptHost.load}).
 */

/** Loads one library into `win`; rejects when it cannot be fetched or does not evaluate. */
export type LibraryLoader = (win: Window, url: string, name: string) => Promise<void>;

export interface ScriptHost {
  window: Window;
  /** Names of the libraries that did not load. */
  failed: string[];
  /**
   * Loads into this window the libraries of `libraries` it has not loaded yet (a library already loaded, or loading, is not
   * loaded again: its globals are shared), one after the other after any load in progress. A library that fails is listed
   * in `failed`. Rejects with an `AbortError` once the host is disposed.
   */
  load(libraries: string[]): Promise<void>;
  /** The function a dotted name such as `OP365.Account.onLoad` points to, bound to its owner; undefined when it is not one. */
  resolve(functionName: string): Function | undefined;
  dispose(): void;
}

/** `/WebResources/{name}`: slashes stay, every other character is encoded per path segment. */
export const webResourceUrl = (name: string): string => `/WebResources/${name.split('/').map(encodeURIComponent).join('/')}`;

/** A web resource name that is not one (it would leave `/WebResources/`, or is a scheme, an absolute path, empty). */
export class WebResourceNameError extends Error {
  constructor(readonly resourceName: unknown) {
    super(`${String(resourceName)} is not a web resource name.`);
  }
}

const decoded = (s: string): string => {
  try {
    return decodeURIComponent(s);
  } catch {
    return s;
  }
};

/** True for a name that stays under `/WebResources/`: no scheme, no `..` segment (also encoded), no leading `/`, no backslash. */
export function isWebResourceName(name: unknown): name is string {
  if (typeof name !== 'string' || name.trim() === '') return false;
  const path = name.split('?')[0]!;
  return [path, decoded(path), decoded(decoded(path))].every((p) => !/^\s*[a-z][a-z0-9+.-]*:/i.test(p) && !p.includes('..') && !p.startsWith('/') && !p.includes('\\') && !p.includes('#'));
}

/**
 * The address of a web resource with query parameters: a query string in `name` is kept and `query` is appended after it
 * (`data`, the record parameters of a form control).
 */
export function webResourceSrc(name: string, query: Record<string, string> = {}): string {
  if (!isWebResourceName(name)) throw new WebResourceNameError(name);
  const at = name.indexOf('?');
  const own = at < 0 ? '' : name.slice(at + 1);
  const added = Object.entries(query).map(([k, v]) => `${encodeURIComponent(k)}=${encodeURIComponent(v)}`);
  const q = [own, ...added].filter(Boolean).join('&');
  return `${webResourceUrl(at < 0 ? name : name.slice(0, at))}${q ? `?${q}` : ''}`;
}

/** Appends a `<script src>`. A script that throws while it evaluates (a syntax error) reports through the window's `error` event. */
export const scriptElementLoader: LibraryLoader = (win, url) =>
  new Promise<void>((resolve, reject) => {
    const doc = win.document;
    const absolute = new URL(url, doc.baseURI === 'about:blank' ? win.parent.location.href : doc.baseURI).href;
    let broken = false;
    const onError = (e: Event) => {
      if ((e as ErrorEvent).filename === absolute) broken = true;
    };
    win.addEventListener('error', onError);
    const script = doc.createElement('script');
    script.onload = () => {
      win.removeEventListener('error', onError);
      if (broken) reject(new Error('script error'));
      else resolve();
    };
    script.onerror = () => {
      win.removeEventListener('error', onError);
      reject(new Error('not loaded'));
    };
    script.src = url;
    doc.head.appendChild(script);
  });

let loader: LibraryLoader = scriptElementLoader;

/** Replaces the library loader (jsdom does not run `<script src>`); undefined restores the default. */
export function setLibraryLoader(next: LibraryLoader | undefined): void {
  loader = next ?? scriptElementLoader;
}

/**
 * Creates the host, calls `install(window)` (the Client API goes there) and loads `libraries` one after the other, each after
 * the previous one finished. A library that fails is listed in `failed` and the next one still loads.
 */
export async function createScriptHost(
  libraries: string[],
  install: (win: Window) => void,
  loadLibrary: LibraryLoader = loader,
  signal?: AbortSignal,
): Promise<ScriptHost> {
  const frame = document.createElement('iframe');
  frame.src = 'about:blank';
  frame.style.display = 'none';
  frame.setAttribute('aria-hidden', 'true');
  frame.tabIndex = -1;
  document.body.appendChild(frame);
  const win = frame.contentWindow;
  if (!win) {
    frame.remove();
    throw new Error('The script host window could not be created.');
  }
  const failed: string[] = [];
  let disposed = false;
  const dispose = () => {
    if (disposed) return;
    disposed = true;
    // Browsers stop an IFrame's timers on removal; jsdom needs close() for that.
    win.close();
    frame.remove();
  };
  // An abort (the form was left while the libraries were loading) removes the window at once; no further library loads.
  signal?.addEventListener('abort', dispose, { once: true });
  const aborted = () => new DOMException('The script host was aborted.', 'AbortError');
  /** Every library asked for, loaded or loading: none is loaded twice. */
  const requested = new Set<string>();
  /** The loads in order: each one starts after the previous one finished. */
  let queue: Promise<void> = Promise.resolve();
  const load = (names: string[]): Promise<void> => {
    const next = names.filter((name) => !requested.has(name));
    for (const name of next) requested.add(name);
    const run = queue.then(async () => {
      for (const name of next) {
        if (disposed) throw aborted();
        try {
          await loadLibrary(win, webResourceUrl(name), name);
        } catch {
          failed.push(name);
        }
      }
      if (disposed) throw aborted();
    });
    // A failed (aborted) load does not stop the queue for a later caller; that caller sees the abort itself.
    queue = run.catch(() => undefined);
    return run;
  };
  try {
    if (signal?.aborted) throw aborted();
    install(win);
    await load(libraries);
  } catch (e) {
    dispose();
    throw e;
  }
  return {
    window: win,
    failed,
    load,
    resolve(functionName) {
      try {
        let owner: unknown = win;
        let value: unknown = win;
        for (const part of functionName.trim().split('.')) {
          owner = value;
          if (value === null || value === undefined) return undefined;
          value = (value as Record<string, unknown>)[part];
        }
        return typeof value === 'function' ? (value as Function).bind(owner) : undefined;
      } catch {
        return undefined;
      }
    },
    dispose,
  };
}

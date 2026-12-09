import { useEffect, useState } from 'react';
import { useAuth } from '../../shell/auth/AuthProvider';
import { lockOf, type LockInfo } from './gitApi';

const FREE: LockInfo = { locked: false, mine: false };

/**
 * Asks, when a designer opens, whether an open Git edit session locks the component (plan X.17c). `undefined` ids ask nothing
 * (a new component). A failed query (no privilege, no Git support) counts as not locked: the server refuses the change anyway.
 * `readOnly` is `locked && !mine`.
 */
export function useLock(componentType: number, objectId: string | undefined): LockInfo & { readOnly: boolean } {
  const { api } = useAuth();
  const [state, setState] = useState<{ key: string; lock: LockInfo }>();
  const key = objectId ? `${componentType}/${objectId}` : undefined;
  useEffect(() => {
    if (!api || !objectId || !key) return;
    let live = true;
    lockOf(api, componentType, objectId).then(
      (lock) => live && setState({ key, lock }),
      () => live && setState({ key, lock: FREE }),
    );
    return () => {
      live = false;
    };
  }, [api, componentType, objectId, key]);
  const lock = state && state.key === key ? state.lock : FREE;
  return { ...lock, readOnly: lock.locked && !lock.mine };
}

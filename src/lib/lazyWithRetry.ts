import { lazy, type ComponentType } from 'react';
import { reportChunkLoadError } from '@/services/incident/incidentService';

/**
 * Chunk error detection helper
 */
function isChunkError(error: unknown): boolean {
  if (!(error instanceof Error)) return false;
  const msg = error.message.toLowerCase();
  return (
    msg.includes('failed to fetch dynamically imported module') ||
    msg.includes('loading chunk') ||
    msg.includes('error loading') ||
    msg.includes('importing a module script failed') ||
    error.name === 'ChunkLoadError'
  );
}

const RELOAD_FLAG_KEY = 'chunk-retry-reload';
// Lock-out window: if we reloaded less than this many ms ago, do not reload again.
// Outside the window, we treat the flag as expired so a brand-new chunk error
// after a successful reload can still trigger one more recovery reload.
const RELOAD_LOCKOUT_MS = 30_000;

function recentlyReloaded(): boolean {
  try {
    const raw = sessionStorage.getItem(RELOAD_FLAG_KEY);
    if (!raw) return false;
    const ts = Number(raw);
    if (!Number.isFinite(ts)) {
      sessionStorage.removeItem(RELOAD_FLAG_KEY);
      return false;
    }
    if (Date.now() - ts > RELOAD_LOCKOUT_MS) {
      sessionStorage.removeItem(RELOAD_FLAG_KEY);
      return false;
    }
    return true;
  } catch {
    return false;
  }
}

function isOffline(): boolean {
  return typeof navigator !== 'undefined' && navigator.onLine === false;
}

async function hardReload(): Promise<never> {
  // Never reload while offline: there is no service worker to serve the shell,
  // so a reload would fetch index.html/chunks over a dead network and leave a
  // blank white page. Surfacing the error lets the boundary show a graceful
  // "needs connection" state and recover when the user is back online.
  if (isOffline()) {
    throw new Error('offline: chunk unavailable (reload suppressed)');
  }

  try {
    sessionStorage.setItem(RELOAD_FLAG_KEY, String(Date.now()));
  } catch {
    /* ignore quota / privacy errors */
  }

  // Best-effort: nuke caches + service worker so the reload picks up new chunk URLs.
  try {
    if ('caches' in window) {
      const keys = await caches.keys();
      await Promise.all(keys.map((k) => caches.delete(k)));
    }
  } catch {
    /* ignore */
  }
  try {
    if (navigator.serviceWorker?.getRegistrations) {
      const regs = await navigator.serviceWorker.getRegistrations();
      await Promise.all(regs.map((r) => r.unregister()));
    }
  } catch {
    /* ignore */
  }

  window.location.reload();
  // Never-resolving promise so React keeps the Suspense boundary mounted during reload.
  return new Promise<never>(() => {});
}

async function loadWithRetry<T>(factory: () => Promise<T>): Promise<T> {
  try {
    const mod = await factory();
    // Successful load — clear any stale reload flag.
    try { sessionStorage.removeItem(RELOAD_FLAG_KEY); } catch { /* ignore */ }
    return mod;
  } catch (err) {
    if (!isChunkError(err)) throw err;

    // Offline: the chunk simply isn't reachable and a reload can't recover it.
    // Throw so the nearest error boundary renders a graceful offline state
    // instead of reloading into a blank page. React.lazy caches this rejection,
    // so recovery happens when the user reconnects: the boundary's 'online'
    // handler clears the error, the cached rejection re-throws while online, and
    // the boundary's chunk-error path then does a single reload to fetch a fresh
    // page (and fresh lazy instances).
    if (isOffline()) throw err;

    // Retry once (Vite often serves the new chunk on the second attempt).
    try {
      const mod = await factory();
      try { sessionStorage.removeItem(RELOAD_FLAG_KEY); } catch { /* ignore */ }
      return mod;
    } catch (retryErr) {
      if (!isChunkError(retryErr)) throw retryErr;

      if (recentlyReloaded()) {
        reportChunkLoadError(
          retryErr instanceof Error ? retryErr : new Error(String(retryErr)),
          'lazyWithRetry exhausted'
        );
        throw retryErr;
      }

      return hardReload() as unknown as T;
    }
  }
}

/**
 * React.lazy wrapper with retry + cache-bust on chunk load failure.
 * Prevents infinite reload loops via a timestamped sessionStorage flag.
 */
export function lazyWithRetry<T extends ComponentType<any>>(
  factory: () => Promise<{ default: T }>
): React.LazyExoticComponent<T> {
  return lazy(() => loadWithRetry(factory));
}

/**
 * Variant for named exports (used by blockRegistry pattern).
 * Wraps a loader that returns a module with named exports.
 */
export function lazyBlockWithRetry(
  loader: () => Promise<Record<string, ComponentType<any>>>,
  exportName: string
): React.LazyExoticComponent<ComponentType<any>> {
  const factory = () =>
    loader().then((mod) => ({ default: mod[exportName] as ComponentType<any> }));

  return lazy(() => loadWithRetry(factory));
}

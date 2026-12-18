/**
 * A route to come back to after the native app reloads the SPA (spec 21 NA-11 §9.1). Turning on "Allow other devices
 * to connect" moves this computer's server to its fixed port, and the app then loads the SPA again at `/`; the desktop
 * settings remember their route just before the call, and the root layout returns there once. Kept in sessionStorage
 * for 2 minutes; only a same-origin path comes back out.
 */

const key = 'otomo.returnTo';
const lifetimeMs = 120_000;
const routePattern = /^\/(?![/\\])[^\s\\]*$/;

type Store = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;

function session(): Store | null {
	try {
		return globalThis.sessionStorage ?? null;
	} catch {
		return null;
	}
}

export function rememberRoute(route: string, now = Date.now(), store = session()): void {
	if (!routePattern.test(route)) return;
	try {
		store?.setItem(key, JSON.stringify({ route, until: now + lifetimeMs }));
	} catch {
		// No storage: the reload lands on the start page.
	}
}

export function forgetRoute(store = session()): void {
	try {
		store?.removeItem(key);
	} catch {
		// Nothing was stored.
	}
}

/** The remembered route, once: it is forgotten either way. Null when none, expired, or not a same-origin path. */
export function takeRememberedRoute(now = Date.now(), store = session()): string | null {
	let raw: string | null;
	try {
		raw = store?.getItem(key) ?? null;
		store?.removeItem(key);
	} catch {
		return null;
	}
	if (!raw) return null;
	try {
		const value = JSON.parse(raw) as { route?: unknown; until?: unknown };
		return typeof value.route === 'string' &&
			routePattern.test(value.route) &&
			typeof value.until === 'number' &&
			value.until > now
			? value.route
			: null;
	} catch {
		return null;
	}
}

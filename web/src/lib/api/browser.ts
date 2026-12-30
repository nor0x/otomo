import { api, getConnection, unwrap, type Schemas } from './client.ts';
import { readApiError, toApiError } from './errors.ts';
import { workspacePath } from './sandboxes.ts';

// An agent's browser: state, driver lease, live view and screenshots (spec 10 §5.3, §6.1, §7).

export type BrowserStatus = Schemas['BrowserStatusDto'];
export type BrowserLease = Schemas['BrowserLeaseDto'];
export type BrowserDriver = Schemas['BrowserDriver'];
export type BrowserMode = Schemas['BrowserMode'];
export type BrowserTab = Schemas['BrowserTab'];

/** `browser.lease` on the agent topic; `reason` is `idle` when control went back after 10 minutes without input. */
export interface BrowserLeaseEvent {
	agentId: string;
	driver: BrowserDriver;
	userId: string | null;
	since: string | null;
	reason: string | null;
}

export const browserQueryKeys = {
	state: (sandboxId: string) => ['sandbox', sandboxId, 'browser'] as const
};

export function getBrowserState(sandboxId: string): Promise<BrowserStatus> {
	return unwrap(api.GET('/api/sandboxes/{id}/browser', { params: { path: { id: sandboxId } } }));
}

export function takeControl(sandboxId: string): Promise<BrowserLease> {
	return unwrap(
		api.POST('/api/sandboxes/{id}/browser/takeover', { params: { path: { id: sandboxId } } })
	);
}

export function giveControlBack(sandboxId: string): Promise<BrowserLease> {
	return unwrap(
		api.POST('/api/sandboxes/{id}/browser/giveback', { params: { path: { id: sandboxId } } })
	);
}

/** The URL bar; only for the user who drives. */
export function navigateBrowser(sandboxId: string, url: string): Promise<unknown> {
	return unwrap(
		api.POST('/api/sandboxes/{id}/browser/navigate', {
			params: { path: { id: sandboxId } },
			body: { url, tabId: null }
		})
	);
}

/** The tab strip; only for the user who drives. */
export function browserTabs(
	sandboxId: string,
	op: 'new' | 'activate' | 'close',
	tabId: string | null = null
): Promise<BrowserTab[]> {
	return unwrap(
		api.POST('/api/sandboxes/{id}/browser/tabs', {
			params: { path: { id: sandboxId } },
			body: { op, tabId, url: null }
		})
	).then((result) => result.tabs);
}

/** A fresh screenshot of the active tab as an object URL (revoke it when done). */
export async function browserScreenshotUrl(
	sandboxId: string,
	connection = getConnection()
): Promise<string> {
	const headers = new Headers({ 'X-Otomo-Client': connection.client });
	if (connection.token) headers.set('Authorization', `Bearer ${connection.token}`);
	let response: Response;
	try {
		response = await fetch(`${connection.baseUrl}/api/sandboxes/${sandboxId}/browser/screenshot`, {
			headers,
			credentials: connection.token ? 'omit' : 'include',
			cache: 'no-store'
		});
	} catch (error) {
		throw toApiError(0, error instanceof Error ? error.message : undefined);
	}
	if (!response.ok) throw await readApiError(response);
	return URL.createObjectURL(await response.blob());
}

export type SavedScreenshot = Schemas['BrowserSavedScreenshotDto'];

/**
 * Takes a screenshot of the active tab (the whole page with `fullPage`) and saves it to `workspace/screenshots/` in
 * the sandbox. Needs no lease and never starts the browser (`409 browser_not_running`).
 */
export function saveBrowserScreenshot(
	sandboxId: string,
	fullPage = false
): Promise<SavedScreenshot> {
	return unwrap(
		api.POST('/api/sandboxes/{id}/browser/screenshots', {
			params: { path: { id: sandboxId } },
			body: { fullPage, tabId: null }
		})
	);
}

/** The absolute sandbox path of a saved screenshot (its `path` is relative to the workspace). */
export function screenshotSandboxPath(saved: Pick<SavedScreenshot, 'path'>): string {
	return `${workspacePath}/${saved.path}`;
}

/** The WebSocket URL of the screen stream (`/ws/sandboxes/{id}/screen`). */
export function screenUrl(
	sandboxId: string,
	connection = getConnection(),
	location: { protocol: string; host: string } = globalThis.location
): string {
	const base = connection.baseUrl
		? new URL(connection.baseUrl)
		: new URL(`${location.protocol}//${location.host}`);
	const protocol = base.protocol === 'https:' ? 'wss:' : 'ws:';
	const query = connection.token
		? `?${new URLSearchParams({ access_token: connection.token })}`
		: '';
	return `${protocol}//${base.host}${base.pathname.replace(/\/$/, '')}/ws/sandboxes/${sandboxId}/screen${query}`;
}

/** Stops the browser and deletes its profile (cookies, logins, site data) in the sandbox. */
export async function resetBrowserProfile(sandboxId: string): Promise<void> {
	await unwrap(
		api.POST('/api/sandboxes/{id}/browser/reset-profile', { params: { path: { id: sandboxId } } })
	);
}

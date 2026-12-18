import { error, redirect } from '@sveltejs/kit';
import { goto } from '$app/navigation';
import { ApiError } from '#lib/api/errors.ts';
import { api, configureApi, unwrap } from '#lib/api/client.ts';
import { compatibility } from '#lib/api/compat.ts';
import { getBridge } from '#lib/native/index.ts';
import { guardRedirect, isRemoteProfile, unauthorizedNativeRoute } from '#lib/session-guard.ts';
import { session } from '#lib/state/session.svelte.ts';
import type { LayoutLoad } from './$types';

export const ssr = false;
export const prerender = false;

let configured = false;
/** The active native profile; the app reloads the page when it changes (spec 21 §9.1 NA-07). */
let profileId: string | null = null;

async function configure(): Promise<boolean> {
	if (configured) return true;
	const bridge = getBridge();
	const connection = await bridge.getConnection();
	if (bridge.isNative && !connection.baseUrl) return false;
	profileId = connection.profileId;
	configureApi(
		{ baseUrl: connection.baseUrl, token: connection.token, client: bridge.platform },
		{
			onUnauthorized: () => {
				// Native: the server refused the device token (revoked, or reset); there is no password login (spec 19 §5.3).
				if (bridge.isNative) {
					if (location.pathname !== '/connect')
						void goto(unauthorizedNativeRoute, { invalidateAll: true });
					return;
				}
				const next = location.pathname + location.search;
				void goto(`/login?next=${encodeURIComponent(next)}`, { invalidateAll: true });
			}
		}
	);
	configured = true;
	return true;
}

/**
 * Loads `/api/meta` and `/api/me` and applies the session guard (spec 19 §5.2), and the API compatibility check
 * (spec 25 §6.4).
 * The path is read untracked: navigation does not reload the session; login, logout
 * and setup navigate with `invalidateAll`.
 */
export const load: LayoutLoad = async ({ url, untrack }) => {
	const pathname = untrack(() => url.pathname);
	const search = untrack(() => url.search);

	if (!(await configure())) {
		if (pathname !== '/connect') redirect(307, '/connect');
		return { meta: null, me: null };
	}

	let meta;
	try {
		meta = await unwrap(api.GET('/api/meta'));
	} catch (e) {
		if (getBridge().isNative && pathname !== '/connect') redirect(307, '/connect');
		error(503, e instanceof ApiError ? e.message : 'The server cannot be reached.');
	}

	// Spec 25 §6.4: a client and a server that do not fit stop here, before any other request.
	const compat = compatibility(meta);
	let me = null;
	if (!meta.needsSetup && compat === 'ok') {
		const { data, response } = await api.GET('/api/me');
		if (response.ok && data) me = data;
		else if (response.status !== 401 && response.status !== 403)
			error(response.status, 'Could not load the session.');
	}

	session.meta = meta;
	session.me = me;

	const native = getBridge().isNative;
	const target = guardRedirect(
		pathname,
		search,
		meta,
		me,
		native,
		native && isRemoteProfile(profileId),
		compat
	);
	if (target && target !== pathname + search) redirect(307, target);
	return { meta, me };
};

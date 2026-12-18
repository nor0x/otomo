import type { Schemas } from '#lib/api/client.ts';
import { incompatibleRoute, type Compatibility } from '#lib/api/compat.ts';

export const publicRoutes = ['/setup', '/login', '/connect'];

/**
 * Where a native app goes when its server no longer accepts the device token (revoked, or the server was reset):
 * `/connect`, which offers to pair again or remove the profile (spec 19 §5.3, spec 21 §9.1 NA-07).
 */
export const unauthorizedNativeRoute = '/connect?reason=unauthorized';

/** The profile ID of the desktop app's own embedded server (spec 21 §9.1 NA-07); every other profile is remote. */
export const localProfileId = 'local';

/** Whether a native app's active profile (`Connection.profileId`) is a paired remote server. */
export function isRemoteProfile(profileId: string | null): boolean {
	return profileId !== null && profileId !== localProfileId;
}

/**
 * Where the root layout sends the user (spec 19 §5.2), or null to stay.
 * `me` is null when there is no session. In a native app (`native`) a missing session means the server refused the
 * app's token: there is no login with a password there, so it goes to `/connect` instead of `/login`.
 * A remote server that needs setup was reset: setting it up from the app would not give the app a session, so a
 * native app on a remote profile (`remoteProfile`) treats it like a refused token (D58).
 * While the SPA and the server do not fit (`compat`, spec 25 §6.4), every route leads to `/incompatible`; a native app
 * may still open `/connect` to switch servers.
 */
export function guardRedirect(
	pathname: string,
	search: string,
	meta: Pick<Schemas['MetaDto'], 'needsSetup'>,
	me: object | null,
	native = false,
	remoteProfile = false,
	compat: Compatibility = 'ok'
): string | null {
	if (compat !== 'ok')
		return pathname === incompatibleRoute || (native && pathname === '/connect')
			? null
			: incompatibleRoute;
	if (pathname === incompatibleRoute) return '/';
	if (meta.needsSetup && native && remoteProfile)
		return pathname === '/connect' ? null : unauthorizedNativeRoute;
	if (meta.needsSetup) return pathname === '/setup' ? null : '/setup';
	if (native && !me) return pathname === '/connect' ? null : unauthorizedNativeRoute;
	if (pathname === '/setup') return me ? '/' : '/login';
	if (!me) {
		if (publicRoutes.includes(pathname)) return null;
		const next = pathname === '/' ? '' : `?next=${encodeURIComponent(pathname + search)}`;
		return `/login${next}`;
	}
	return pathname === '/login' ? safeNext(new URLSearchParams(search).get('next')) : null;
}

/** Only same-app paths are allowed after login (no `//host` or absolute URLs). */
export function safeNext(next: string | null): string {
	return next && next.startsWith('/') && !next.startsWith('//') && !next.startsWith('/\\')
		? next
		: '/';
}

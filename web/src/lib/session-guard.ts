import type { Schemas } from '#lib/api/client.ts';

export const publicRoutes = ['/setup', '/login', '/connect'];

/**
 * Where a native app goes when its server no longer accepts the device token (revoked, or the server was reset):
 * `/connect`, which offers to pair again or remove the profile (spec 19 §5.3, spec 21 §9.1 NA-07).
 */
export const unauthorizedNativeRoute = '/connect?reason=unauthorized';

/**
 * Where the root layout sends the user (spec 19 §5.2), or null to stay.
 * `me` is null when there is no session. In a native app (`native`) a missing session means the server refused the
 * app's token: there is no login with a password there, so it goes to `/connect` instead of `/login`.
 */
export function guardRedirect(
	pathname: string,
	search: string,
	meta: Pick<Schemas['MetaDto'], 'needsSetup'>,
	me: object | null,
	native = false
): string | null {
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

import type { Schemas } from '#lib/api/client.ts';

export const publicRoutes = ['/setup', '/login', '/connect'];

/**
 * Where the root layout sends the user (spec 19 §5.2), or null to stay.
 * `me` is null when there is no session.
 */
export function guardRedirect(
	pathname: string,
	search: string,
	meta: Pick<Schemas['MetaDto'], 'needsSetup'>,
	me: object | null
): string | null {
	if (meta.needsSetup) return pathname === '/setup' ? null : '/setup';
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

import type { Schemas } from './client.ts';

// API compatibility between this SPA and its server (spec 03 §5, spec 25 §6.4, D69).

/**
 * The API this SPA was built against: the server's `MetaEndpoints.ApiVersion` of the same commit (a test checks that
 * they are equal). Raise both together on a breaking change.
 */
export const CLIENT_API_VERSION = 1;

/** The oldest server API this SPA works with. Raise it when the SPA needs something older servers lack. */
export const MIN_SERVER_API_VERSION = 1;

export type Compatibility = 'ok' | 'appTooOld' | 'serverTooOld';

export function compatibility(
	meta: Pick<Schemas['MetaDto'], 'apiVersion' | 'minClientApiVersion'>,
	client = CLIENT_API_VERSION,
	minServer = MIN_SERVER_API_VERSION
): Compatibility {
	if (client < meta.minClientApiVersion) return 'appTooOld';
	if (meta.apiVersion < minServer) return 'serverTooOld';
	return 'ok';
}

/** Where every route leads while the SPA and the server do not fit. */
export const incompatibleRoute = '/incompatible';

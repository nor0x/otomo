import { api, getConnection, unwrap, type ApiConnection, type Schemas } from './client.ts';

// Home designs (spec 26 §5.1): designs resolved for the home surface, the catalog and home data.

export type ResolvedDesign = Schemas['HomeResolvedDesignDto'];
export type ResolvedTheme = Schemas['HomeResolvedThemeDto'];
export type HomeCatalog = Schemas['HomeCatalogDto'];
export type HomeData = Schemas['HomeDataDto'];
/** A theme the user may apply to the whole app (spec 26 §6.7). */
export type AppTheme = Schemas['HomeAppThemeDto'];

export const homeQueryKeys = {
	all: ['home'] as const,
	design: (ref: string, version: number | null) => ['home', 'design', ref, version] as const,
	catalog: ['home', 'catalog'] as const,
	appThemes: ['home', 'app-themes'] as const
};

/** A design ready for the surface: tokens, fonts, background and the server's sanitized, scoped CSS. */
export function resolveDesign(ref: string, version: number | null = null): Promise<ResolvedDesign> {
	return unwrap(
		api.GET('/api/home/designs/resolve', {
			params: { query: { ref, ...(version === null ? {} : { version }) } }
		})
	);
}

/** The themes that qualify as the app theme: app-wide and passing contrast, with the tokens that apply. */
export function getAppThemes(): Promise<AppTheme[]> {
	return unwrap(api.GET('/api/home/app-themes'));
}

export function getHomeCatalog(): Promise<HomeCatalog> {
	return unwrap(api.GET('/api/home/catalog'));
}

/** The URL of a pack asset (`/api/home/assets/{sha256}`) on the active server. */
export function assetUrl(path: string, connection: ApiConnection = getConnection()): string {
	return `${connection.baseUrl}${path}`;
}

/** The home data scopes of `homeApi` 1 (spec 26 §5.3). */
export const homeScopes = [
	'user',
	'workspace',
	'now',
	'agents',
	'inbox',
	'threads',
	'delegations',
	'jobs',
	'artifacts',
	'knowledge',
	'prompts',
	'usage'
] as const;
export type HomeScope = (typeof homeScopes)[number];

export type HomeAgent = Schemas['HomeAgentDto'];

/** Home data for the signed-in user, only the scopes asked for (the others are null). */
export function getHomeData(scopes: readonly HomeScope[]): Promise<HomeData> {
	return unwrap(api.GET('/api/home/data', { params: { query: { scopes: scopes.join(',') } } }));
}

/** The view-only screen stream of an agent's computer (`/ws/agents/{id}/computer/screen`, spec 26 §6.8). */
export function watchScreenUrl(
	agentId: string,
	connection: ApiConnection = getConnection(),
	location: { protocol: string; host: string } = globalThis.location
): string {
	const base = connection.baseUrl
		? new URL(connection.baseUrl)
		: new URL(`${location.protocol}//${location.host}`);
	const protocol = base.protocol === 'https:' ? 'wss:' : 'ws:';
	const query = connection.token
		? `?${new URLSearchParams({ access_token: connection.token })}`
		: '';
	return `${protocol}//${base.host}${base.pathname.replace(/\/$/, '')}/ws/agents/${agentId}/computer/screen${query}`;
}

/** One snapshot of an agent computer's screen as an object URL (revoke it), or null when there is no screen. */
export async function screenSnapshot(
	agentId: string,
	connection: ApiConnection = getConnection(),
	fetcher: typeof fetch = fetch
): Promise<string | null> {
	const response = await fetcher(`${connection.baseUrl}/api/agents/${agentId}/computer/snapshot`, {
		credentials: connection.token ? 'omit' : 'include',
		headers: {
			'X-Otomo-Client': connection.client,
			...(connection.token ? { Authorization: `Bearer ${connection.token}` } : {})
		}
	});
	if (!response.ok) return null;
	return URL.createObjectURL(await response.blob());
}

/** A script block's stored value for this user (`null` when none), spec 26 §5.6. */
export async function getBlockStorage(instance: string): Promise<unknown> {
	const result = await unwrap(
		api.GET('/api/home/block-storage', { params: { query: { instance } } })
	);
	return result.value ?? null;
}

/** Stores a script block's value for this user (JSON, at most 64 KB). */
export async function setBlockStorage(instance: string, value: unknown): Promise<void> {
	await unwrap(
		api.PUT('/api/home/block-storage', {
			params: { query: { instance } },
			body: { value: value as never }
		})
	);
}

/** Fetches a home URL of the active server with the app's credentials (frames and assets in native apps). */
export async function fetchHome(
	url: string,
	connection: ApiConnection = getConnection(),
	fetcher: typeof fetch = fetch
): Promise<Response> {
	const response = await fetcher(url.startsWith('/') ? `${connection.baseUrl}${url}` : url, {
		credentials: connection.token ? 'omit' : 'include',
		headers: {
			'X-Otomo-Client': connection.client,
			...(connection.token ? { Authorization: `Bearer ${connection.token}` } : {})
		}
	});
	if (!response.ok) throw new Error(`${response.status} ${response.statusText}`);
	return response;
}

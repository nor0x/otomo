import { api, getConnection, unwrap, type ApiConnection, type Schemas } from './client.ts';

// Home designs (spec 26 §5.1): designs resolved for the home surface, the catalog and home data.

export type ResolvedDesign = Schemas['HomeResolvedDesignDto'];
export type ResolvedTheme = Schemas['HomeResolvedThemeDto'];
export type HomeCatalog = Schemas['HomeCatalogDto'];
export type HomeData = Schemas['HomeDataDto'];

export const homeQueryKeys = {
	all: ['home'] as const,
	design: (ref: string, version: number | null) => ['home', 'design', ref, version] as const,
	catalog: ['home', 'catalog'] as const
};

/** A design ready for the surface: tokens, fonts, background and the server's sanitized, scoped CSS. */
export function resolveDesign(ref: string, version: number | null = null): Promise<ResolvedDesign> {
	return unwrap(
		api.GET('/api/home/designs/resolve', {
			params: { query: { ref, ...(version === null ? {} : { version }) } }
		})
	);
}

export function getHomeCatalog(): Promise<HomeCatalog> {
	return unwrap(api.GET('/api/home/catalog'));
}

/** The URL of a pack asset (`/api/home/assets/{sha256}`) on the active server. */
export function assetUrl(path: string, connection: ApiConnection = getConnection()): string {
	return `${connection.baseUrl}${path}`;
}

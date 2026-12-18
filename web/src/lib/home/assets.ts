import type { ApiConnection } from '#lib/api/client.ts';

// Pack assets on the home surface (spec 26 §8.3). The server writes them as `/api/home/assets/{sha256}`. In the
// browser they load from the server by URL; native apps send a bearer token that CSS cannot, so there they load as
// `blob:` URLs (D60).

const assetPattern = /\/api\/home\/assets\/[0-9a-f]{64}/g;

/** Every asset path in the given texts, once each. */
export function assetPaths(texts: readonly (string | null | undefined)[]): string[] {
	const found = new Set<string>();
	for (const text of texts)
		for (const match of text?.matchAll(assetPattern) ?? []) found.add(match[0]);
	return [...found];
}

/** Replaces asset paths by the URLs `urls` holds for them. */
export function replaceAssets(text: string, urls: ReadonlyMap<string, string>): string {
	return text.replace(assetPattern, (path) => urls.get(path) ?? path);
}

/**
 * The URL to load each asset from. Without a token: the server URL. With one: an object URL of the fetched bytes
 * (the caller revokes them with {@link revokeAssets}); an asset that fails to load keeps its path and stays blank.
 */
export async function loadAssets(
	paths: readonly string[],
	connection: ApiConnection,
	fetcher: typeof fetch = fetch
): Promise<Map<string, string>> {
	const urls = new Map<string, string>();
	if (!connection.token) {
		for (const path of paths) urls.set(path, `${connection.baseUrl}${path}`);
		return urls;
	}
	await Promise.all(
		paths.map(async (path) => {
			try {
				const response = await fetcher(`${connection.baseUrl}${path}`, {
					credentials: 'omit',
					headers: {
						Authorization: `Bearer ${connection.token}`,
						'X-Otomo-Client': connection.client
					}
				});
				if (response.ok) urls.set(path, URL.createObjectURL(await response.blob()));
			} catch {
				// Offline: the asset stays blank.
			}
		})
	);
	return urls;
}

export function revokeAssets(urls: ReadonlyMap<string, string>): void {
	for (const url of urls.values()) if (url.startsWith('blob:')) URL.revokeObjectURL(url);
}

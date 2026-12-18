import { api, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';

// User preferences (spec 20 §4.1, §5): one JSON document per key, validated on the server against its schema. The
// ETag is the document's stamp; "0" while the user still sees the defaults.

export type PreferenceKey = 'appearance' | 'chat' | 'home' | 'layout';
export type Preference = Schemas['PreferenceDto'];

export interface PreferenceWithEtag<T> {
	value: T;
	isDefault: boolean;
	etag: string;
}

function withEtag<T>(result: {
	data?: unknown;
	error?: unknown;
	response: Response;
}): PreferenceWithEtag<T> {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	const data = result.data as Preference;
	return {
		value: data.value as T,
		isDefault: data.isDefault,
		etag: result.response.headers.get('ETag') ?? '"0"'
	};
}

export async function getPreference<T>(key: PreferenceKey): Promise<PreferenceWithEtag<T>> {
	return withEtag<T>(await api.GET('/api/preferences/{key}', { params: { path: { key } } }));
}

export async function putPreference<T>(
	key: PreferenceKey,
	etag: string,
	value: T
): Promise<PreferenceWithEtag<T>> {
	return withEtag<T>(
		await api.PUT('/api/preferences/{key}', {
			params: { path: { key } },
			headers: { 'If-Match': etag },
			// The body is the document itself (any JSON); the server validates it.
			body: value as never
		})
	);
}

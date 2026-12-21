import createClient, { type Client, type Middleware } from 'openapi-fetch';
import { ApiError, readApiError, toApiError } from './errors.ts';
import type { components, paths } from './schema.d.ts';

export type Schemas = components['schemas'];

export interface ApiConnection {
	/** Empty string means same origin (browser). */
	baseUrl: string;
	/** Bearer token (native apps); null uses the session cookie. */
	token: string | null;
	/** Sent as `X-Otomo-Client` (CSRF check, spec 03 §5.5). */
	client: string;
}

export interface ApiHandlers {
	/** Called when a request fails with 401 outside the auth endpoints. */
	onUnauthorized?: () => void;
}

/** Paths whose 401 is an expected answer, not an expired session. */
const authPaths = [
	'/api/auth/login',
	'/api/auth/passkey/login',
	'/api/auth/token',
	'/api/setup',
	'/api/me'
];

/** Adds the auth and client headers and reports expired sessions (spec 19 §5.3). */
export function createApiMiddleware(
	connection: ApiConnection,
	handlers: ApiHandlers = {}
): Middleware {
	return {
		onRequest({ request }) {
			request.headers.set('X-Otomo-Client', connection.client);
			if (connection.token) request.headers.set('Authorization', `Bearer ${connection.token}`);
			return request;
		},
		onResponse({ request, response }) {
			if (response.status === 401) {
				const path = new URL(request.url).pathname;
				if (!authPaths.includes(path)) handlers.onUnauthorized?.();
			}
			return response;
		}
	};
}

export function createApi(connection: ApiConnection, handlers: ApiHandlers = {}): Client<paths> {
	const client = createClient<paths>({
		baseUrl: connection.baseUrl,
		credentials: connection.token ? 'omit' : 'include'
	});
	client.use(createApiMiddleware(connection, handlers));
	return client;
}

let connection: ApiConnection = { baseUrl: '', token: null, client: 'web' };

/** The typed client for the active server. Reassigned by {@link configureApi}. */
export let api: Client<paths> = createApi(connection);

/**
 * The URL a sandboxed frame loads a server document from (spec 14 §9.1, spec 26 §5.6, D73). In the browser it is the
 * server's URL, which the frame requests with the session cookie. The native apps' pages are on their bundled origin
 * and hold a bearer token a frame cannot send: their web host answers `/_frame/<path>` with the active server's
 * document, fetched with the token, under `sandbox allow-scripts`.
 */
export function frameUrl(path: string, current: ApiConnection = connection): string {
	const native =
		!!current.token &&
		!!current.baseUrl &&
		typeof location !== 'undefined' &&
		URL.canParse(current.baseUrl) &&
		new URL(current.baseUrl).origin !== location.origin;
	return native ? `/_frame${path}` : `${current.baseUrl}${path}`;
}

/** Points the client at a server; called once at startup with the bridge's connection. */
export function configureApi(next: ApiConnection, handlers: ApiHandlers = {}): void {
	connection = next;
	api = createApi(next, handlers);
}

export function getConnection(): ApiConnection {
	return connection;
}

/**
 * Returns the data of an openapi-fetch result, or throws an {@link ApiError}.
 * Network failures become `ApiError` with status 0 and `network_error`.
 */
export async function unwrap<T>(
	result: Promise<{ data?: T; error?: unknown; response: Response }>
): Promise<T> {
	let settled: { data?: T; error?: unknown; response: Response };
	try {
		settled = await result;
	} catch (error) {
		if (error instanceof ApiError) throw error;
		throw toApiError(0, error instanceof Error ? error.message : undefined);
	}
	if (!settled.response.ok) {
		throw toApiError(settled.response.status, settled.error, settled.response.statusText);
	}
	return settled.data as T;
}

/** Uploads one file as multipart form data (`POST /api/files`). */
export async function uploadFile(file: File, origin = 'ChatUpload'): Promise<Schemas['FileDto']> {
	const form = new FormData();
	form.append('file', file);
	form.append('origin', origin);
	const headers = new Headers({ 'X-Otomo-Client': connection.client });
	if (connection.token) headers.set('Authorization', `Bearer ${connection.token}`);
	const response = await fetch(`${connection.baseUrl}/api/files`, {
		method: 'POST',
		body: form,
		headers,
		credentials: connection.token ? 'omit' : 'include'
	});
	if (!response.ok) throw await readApiError(response);
	return (await response.json()) as Schemas['FileDto'];
}

/** Posts multipart form data to an API path with the connection's headers; throws `ApiError` on failure. */
export async function postForm<T>(path: string, form: FormData, signal?: AbortSignal): Promise<T> {
	const headers = new Headers({ 'X-Otomo-Client': connection.client });
	if (connection.token) headers.set('Authorization', `Bearer ${connection.token}`);
	let response: Response;
	try {
		response = await fetch(`${connection.baseUrl}${path}`, {
			method: 'POST',
			body: form,
			headers,
			signal,
			credentials: connection.token ? 'omit' : 'include'
		});
	} catch (error) {
		if (error instanceof DOMException && error.name === 'AbortError') throw error;
		throw toApiError(0, error instanceof Error ? error.message : undefined);
	}
	if (!response.ok) throw await readApiError(response);
	return (await response.json()) as T;
}

/** An upload that reports progress (0–1) and can be aborted. */
export interface UploadJob {
	done: Promise<Schemas['FileDto']>;
	abort: () => void;
}

/** Uploads one file with `XMLHttpRequest`, which reports upload progress (`fetch` does not). */
export function uploadFileWithProgress(
	file: File,
	onProgress: (fraction: number) => void,
	origin = 'ChatUpload'
): UploadJob {
	const xhr = new XMLHttpRequest();
	const done = new Promise<Schemas['FileDto']>((resolve, reject) => {
		const form = new FormData();
		form.append('file', file);
		form.append('origin', origin);
		xhr.open('POST', `${connection.baseUrl}/api/files`);
		xhr.setRequestHeader('X-Otomo-Client', connection.client);
		if (connection.token) xhr.setRequestHeader('Authorization', `Bearer ${connection.token}`);
		xhr.withCredentials = !connection.token;
		xhr.responseType = 'text';
		xhr.upload.onprogress = (event) => {
			if (event.lengthComputable) onProgress(event.loaded / event.total);
		};
		xhr.onload = () => {
			let body: unknown = undefined;
			try {
				body = JSON.parse(xhr.responseText);
			} catch {
				// not JSON
			}
			if (xhr.status >= 200 && xhr.status < 300) resolve(body as Schemas['FileDto']);
			else reject(toApiError(xhr.status, body, xhr.statusText));
		};
		xhr.onerror = () => reject(toApiError(0, undefined));
		xhr.onabort = () => reject(toApiError(0, { errorCode: 'aborted', title: 'Upload cancelled' }));
		xhr.send(form);
	});
	return { done, abort: () => xhr.abort() };
}

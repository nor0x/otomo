import { describe, expect, it, vi } from 'vitest';
import { ApiError } from './errors.ts';
import { createApi, frameUrl, unwrap } from './client.ts';

function mockFetch(status: number, body: unknown = {}) {
	const calls: Request[] = [];
	const fetch = vi.fn((input: Request) => {
		calls.push(input);
		const init = { status, headers: { 'content-type': 'application/problem+json' } };
		return Promise.resolve(new Response(status === 204 ? null : JSON.stringify(body), init));
	});
	vi.stubGlobal('fetch', fetch);
	return calls;
}

describe('api client middleware', () => {
	it('sends the client header and cookies when there is no token', async () => {
		const calls = mockFetch(200, { ok: true });
		const api = createApi({ baseUrl: 'http://server', token: null, client: 'web' });
		await api.GET('/api/meta');
		expect(calls[0].headers.get('X-Otomo-Client')).toBe('web');
		expect(calls[0].headers.has('Authorization')).toBe(false);
		expect(calls[0].credentials).toBe('include');
	});

	it('sends a bearer token and no cookies for native connections', async () => {
		const calls = mockFetch(200, {});
		const api = createApi({ baseUrl: 'http://server', token: 'otd_abc', client: 'android' });
		await api.GET('/api/me');
		expect(calls[0].headers.get('Authorization')).toBe('Bearer otd_abc');
		expect(calls[0].headers.get('X-Otomo-Client')).toBe('android');
		expect(calls[0].credentials).toBe('omit');
	});

	it('reports 401 on normal endpoints but not on auth endpoints', async () => {
		mockFetch(401, { errorCode: 'unauthenticated', title: 'Unauthorized' });
		const onUnauthorized = vi.fn();
		const api = createApi(
			{ baseUrl: 'http://server', token: null, client: 'web' },
			{ onUnauthorized }
		);

		await api.GET('/api/me');
		await api.POST('/api/auth/login', { body: { email: 'a', password: 'b', rememberMe: false } });
		expect(onUnauthorized).not.toHaveBeenCalled();

		await api.GET('/api/devices', { params: { query: {} } });
		expect(onUnauthorized).toHaveBeenCalledOnce();
	});
});

describe('unwrap', () => {
	it('returns data on success', async () => {
		mockFetch(200, { serverVersion: '1.0.0' });
		const api = createApi({ baseUrl: 'http://server', token: null, client: 'web' });
		const meta = await unwrap(api.GET('/api/meta'));
		expect(meta.serverVersion).toBe('1.0.0');
	});

	it('throws ApiError with the problem fields', async () => {
		mockFetch(409, { errorCode: 'already_set_up', title: 'Conflict', detail: 'Done already.' });
		const api = createApi({ baseUrl: 'http://server', token: null, client: 'web' });
		const error = await unwrap(
			api.POST('/api/setup', { body: { displayName: 'a', email: 'a@b.c', password: '12345678' } })
		).catch((e: unknown) => e);
		expect(error).toBeInstanceOf(ApiError);
		expect((error as ApiError).errorCode).toBe('already_set_up');
		expect((error as ApiError).status).toBe(409);
	});

	it('turns network failures into network_error', async () => {
		vi.stubGlobal(
			'fetch',
			vi.fn(() => Promise.reject(new TypeError('Failed to fetch')))
		);
		const api = createApi({ baseUrl: 'http://server', token: null, client: 'web' });
		const error = (await unwrap(api.GET('/api/meta')).catch((e: unknown) => e)) as ApiError;
		expect(error.errorCode).toBe('network_error');
		expect(error.status).toBe(0);
	});
});

describe('frameUrl', () => {
	const path = '/api/home/blocks/p/1/radar/frame';

	it('is the server URL in the browser, with or without a token on the same origin', () => {
		expect(frameUrl(path, { baseUrl: '', token: null, client: 'web' })).toBe(path);
		expect(frameUrl(path, { baseUrl: 'https://otomo.example', token: null, client: 'web' })).toBe(
			`https://otomo.example${path}`
		);
	});

	it("is the native host's frame route with a token for another origin (D73)", () => {
		vi.stubGlobal('location', { origin: 'app://0.0.0.1' });
		try {
			expect(
				frameUrl(path, { baseUrl: 'http://127.0.0.1:5391', token: 't', client: 'linux' })
			).toBe(`/_frame${path}`);
			// The SPA served by the server itself (the native fallback): same origin, the server's URL.
			vi.stubGlobal('location', { origin: 'http://127.0.0.1:5391' });
			expect(
				frameUrl(path, { baseUrl: 'http://127.0.0.1:5391', token: 't', client: 'linux' })
			).toBe(`http://127.0.0.1:5391${path}`);
		} finally {
			vi.unstubAllGlobals();
		}
	});
});

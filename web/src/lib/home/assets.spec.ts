import { describe, expect, it, vi } from 'vitest';
import { assetPaths, loadAssets, replaceAssets, revokeAssets } from './assets.ts';

const a = `/api/home/assets/${'a'.repeat(64)}`;
const b = `/api/home/assets/${'b'.repeat(64)}`;

describe('home assets', () => {
	it('are found once each and replaced', () => {
		const css = `.x { background: url("${a}"); } .y { background: url("${a}"), url("${b}"); }`;
		expect(assetPaths([css, null, `url(${b})`])).toEqual([a, b]);
		expect(replaceAssets(css, new Map([[a, 'blob:1']]))).toBe(
			`.x { background: url("blob:1"); } .y { background: url("blob:1"), url("${b}"); }`
		);
	});

	it('load from the server in the browser', async () => {
		const fetcher = vi.fn();
		const urls = await loadAssets([a], { baseUrl: '', token: null, client: 'web' }, fetcher);
		expect(urls.get(a)).toBe(a);
		expect(fetcher).not.toHaveBeenCalled();
	});

	it('load as blob URLs with a bearer token in native apps', async () => {
		const fetcher = vi.fn((url: string) =>
			Promise.resolve(
				url.endsWith('b'.repeat(64)) ? new Response('', { status: 404 }) : new Response('font')
			)
		);
		const urls = await loadAssets(
			[a, b],
			{ baseUrl: 'https://otomo.example', token: 'secret', client: 'android' },
			fetcher as unknown as typeof fetch
		);
		expect(fetcher).toHaveBeenCalledWith(`https://otomo.example${a}`, {
			credentials: 'omit',
			headers: { Authorization: 'Bearer secret', 'X-Otomo-Client': 'android' }
		});
		expect(urls.get(a)).toMatch(/^blob:/);
		expect(urls.has(b)).toBe(false);
		revokeAssets(urls);
	});
});

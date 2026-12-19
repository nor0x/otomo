import { afterEach, describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { configureApi } from '#lib/api/client.ts';
import QueryHost from '#lib/testing/query-host.svelte';
import HtmlRenderer from './html-renderer.svelte';

// HTML artifacts are untrusted active content (spec 14 §8): the frame is sandboxed with allow-scripts only.

const file = { path: 'site/index.html', mimeType: 'text/html', sizeBytes: 200 };
const id = '0190aaaa-0000-7000-8000-000000000002';

function mount(version: number) {
	return render(QueryHost, {
		props: { component: HtmlRenderer as never, props: { artifactId: id, version, file } }
	});
}

async function frame(): Promise<HTMLIFrameElement> {
	await vi.waitFor(() =>
		expect(document.querySelector('[data-testid="artifact-html"]')).not.toBeNull()
	);
	return document.querySelector<HTMLIFrameElement>('[data-testid="artifact-html"]')!;
}

afterEach(() => {
	configureApi({ baseUrl: '', token: null, client: 'web' });
	vi.unstubAllGlobals();
});

describe('HtmlRenderer', () => {
	it('loads the files endpoint in a frame with sandbox="allow-scripts" and no allow-same-origin', async () => {
		// A server that is not there: the frame's own request goes nowhere.
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: null, client: 'web' });
		await mount(3);
		const iframe = await frame();
		expect(iframe.getAttribute('sandbox')).toBe('allow-scripts');
		expect(iframe.sandbox.contains('allow-same-origin')).toBe(false);
		expect(iframe.getAttribute('src')).toBe(
			`http://127.0.0.1:9/api/artifacts/${id}/versions/3/files/site/index.html`
		);
		expect(iframe.getAttribute('referrerpolicy')).toBe('no-referrer');
	});

	it("with a bearer token (the native apps) loads the page from the host's frame route", async () => {
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: 'test-token', client: 'web' });
		const fetched: string[] = [];
		vi.stubGlobal('fetch', (input: RequestInfo | URL) => {
			fetched.push(input instanceof Request ? input.url : input.toString());
			return Promise.reject(new Error('no fetch expected'));
		});
		await mount(1);
		const iframe = await frame();
		expect(iframe.getAttribute('sandbox')).toBe('allow-scripts');
		expect(iframe.hasAttribute('srcdoc')).toBe(false);
		expect(iframe.getAttribute('src')).toBe(
			`/_frame/api/artifacts/${id}/versions/1/files/site/index.html`
		);
		expect(fetched).toEqual([]);
	});
});

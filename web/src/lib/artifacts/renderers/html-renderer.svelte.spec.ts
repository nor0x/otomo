import { afterEach, describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { configureApi } from '#lib/api/client.ts';
import QueryHost from '#lib/testing/query-host.svelte';
import HtmlRenderer from './html-renderer.svelte';

// HTML artifacts are untrusted active content (spec 14 §8): the frame is sandboxed with allow-scripts only.

declare global {
	interface Window {
		__artifactXss?: number;
	}
}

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
	delete window.__artifactXss;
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

	it('with a bearer token passes the page as srcdoc, and its scripts cannot reach otomo', async () => {
		configureApi({ baseUrl: '', token: 'test-token', client: 'web' });
		const page = `<script>
			let reached = false;
			try { parent.window.__artifactXss = 1; reached = !!parent.document.body; } catch { reached = false; }
			parent.postMessage({ artifactProbe: true, reached }, '*');
		</script>`;
		const fetched: Request[] = [];
		vi.stubGlobal('fetch', (input: RequestInfo | URL, init?: RequestInit) => {
			fetched.push(new Request(input, init));
			return Promise.resolve(new Response(page, { headers: { 'Content-Type': 'text/html' } }));
		});
		const probe = new Promise<{ reached: boolean }>((resolve) => {
			window.addEventListener(
				'message',
				(event: MessageEvent<{ artifactProbe?: boolean; reached: boolean }>) => {
					if (event.data?.artifactProbe) resolve(event.data);
				}
			);
		});

		await mount(1);
		const iframe = await frame();
		expect(iframe.getAttribute('sandbox')).toBe('allow-scripts');
		expect(iframe.hasAttribute('src')).toBe(false);
		expect(iframe.srcdoc).toContain('artifactProbe');
		expect(fetched[0]?.headers.get('Authorization')).toBe('Bearer test-token');

		const result = await probe;
		expect(result.reached).toBe(false);
		expect(window.__artifactXss).toBeUndefined();
	});
});

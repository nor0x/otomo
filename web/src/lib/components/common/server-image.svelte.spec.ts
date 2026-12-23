import { afterEach, describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { configureApi } from '#lib/api/client.ts';
import type { ThreadEntry } from '#lib/api/threads.ts';
import type { ToolCallView } from '#lib/components/chat/chat-items.ts';
import ToolCallCard from '#lib/components/chat/tool-call-card.svelte';
import UserMessage from '#lib/components/chat/user-message.svelte';
import ServerImage from './server-image.svelte';

// Images the server serves by URL: the browser loads them with its cookie; native apps, which authenticate
// with a bearer token, load them into blob: URLs, which the bundled SPA's policy allows (D38, spec 21 §11).

// A 1×1 transparent PNG.
const png = Uint8Array.from(
	atob(
		'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=='
	),
	(c) => c.charCodeAt(0)
);
const url = 'http://127.0.0.1:9/api/files/0190aaaa-0000-7000-8000-000000000003';

function stubFetch(response: () => Response) {
	const fetched: Request[] = [];
	vi.stubGlobal('fetch', (input: RequestInfo | URL, init?: RequestInit) => {
		fetched.push(new Request(input, init));
		return Promise.resolve(response());
	});
	return fetched;
}

afterEach(() => {
	configureApi({ baseUrl: '', token: null, client: 'web' });
	vi.unstubAllGlobals();
	vi.restoreAllMocks();
});

describe('ServerImage', () => {
	it('in the browser loads the URL itself, lazily, and links to it', async () => {
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: null, client: 'web' });
		const fetched = stubFetch(() => new Response(png));
		await render(ServerImage, { url, alt: 'photo.png' });

		const img = page.getByRole('img', { name: 'photo.png' });
		await expect.element(img).toHaveAttribute('src', url);
		await expect.element(img).toHaveAttribute('loading', 'lazy');
		const link = page.getByRole('link');
		await expect.element(link).toHaveAttribute('href', url);
		await expect.element(link).toHaveAttribute('target', '_blank');
		expect(fetched).toEqual([]);
	});

	it('with a bearer token fetches the file into a blob: URL and shows it larger in a dialog', async () => {
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: 'test-token', client: 'web' });
		const fetched = stubFetch(
			() => new Response(png, { headers: { 'Content-Type': 'image/png' } })
		);
		const revoke = vi.spyOn(URL, 'revokeObjectURL');
		const view = await render(ServerImage, { url, alt: 'photo.png' });

		const img = page.getByRole('img', { name: 'photo.png' }).first();
		await vi.waitFor(() => expect(img.element().getAttribute('src')).toMatch(/^blob:/));
		expect(fetched).toHaveLength(1);
		expect(fetched[0].url).toBe(url);
		expect(fetched[0].headers.get('Authorization')).toBe('Bearer test-token');
		expect(fetched[0].credentials).toBe('omit');
		expect(document.querySelector(`[src="${url}"]`)).toBeNull();
		expect(document.querySelector('a')).toBeNull();

		const src = img.element().getAttribute('src');
		await page.getByRole('button', { name: 'Show photo.png larger' }).click();
		const dialog = page.getByRole('dialog');
		await expect.element(dialog).toBeVisible();
		expect(dialog.element().querySelector('img')?.getAttribute('src')).toBe(src);

		await view.unmount();
		expect(revoke).toHaveBeenCalledWith(src);
	});

	it('says so when the file cannot be loaded', async () => {
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: 'test-token', client: 'web' });
		stubFetch(
			() => new Response('{}', { status: 404, headers: { 'Content-Type': 'application/json' } })
		);
		await render(ServerImage, { url, alt: 'photo.png' });

		await expect.element(page.getByText('Image not available')).toBeVisible();
		await expect
			.element(page.getByRole('img', { name: 'photo.png' }))
			.toHaveAttribute('data-status', 'failed');
	});
});

describe('ToolCallCard images (issue 33)', () => {
	const call: ToolCallView = {
		id: 'c1',
		name: 'cli.mcp__otomo__browser_screenshot',
		argumentsJson: '{"ref":"e74"}',
		runId: null,
		status: 'Succeeded',
		progress: null,
		durationMs: 320,
		startedAt: null,
		result: {
			toolCallId: 'c1',
			status: 'Ok',
			isTruncated: false,
			content: [
				{ type: 'text', text: 'Screenshot saved.' },
				{
					type: 'image',
					file: { fileId: 'f1', fileName: 'image-2.png', mimeType: 'image/png', sizeBytes: 70 }
				}
			]
		} as unknown as ToolCallView['result']
	};

	it('loads the image only when the card is expanded', async () => {
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: 'test-token', client: 'web' });
		const fetched = stubFetch(
			() => new Response(png, { headers: { 'Content-Type': 'image/png' } })
		);
		await render(ToolCallCard, { call });
		expect(fetched).toEqual([]);
		expect(document.querySelector('img')).toBeNull();

		await page.getByRole('button', { name: /browser_screenshot/ }).click();
		await expect.element(page.getByTestId('tool-result')).toHaveTextContent('Screenshot saved.');
		await vi.waitFor(() =>
			expect(
				document.querySelector('[data-testid="tool-images"] img')?.getAttribute('src')
			).toMatch(/^blob:/)
		);
		expect(fetched.map((r) => r.url)).toEqual(['http://127.0.0.1:9/api/files/f1']);
	});

	it('falls back to the text placeholder when the image does not load', async () => {
		// Nothing listens on this port: the <img> itself fails.
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: null, client: 'web' });
		await render(ToolCallCard, { call });
		await page.getByRole('button', { name: /browser_screenshot/ }).click();
		await expect.element(page.getByText('[image-2.png]')).toBeVisible();
		expect(document.querySelector('[data-testid="tool-images"] img')).toBeNull();
	});
});

describe('UserMessage attachments', () => {
	const entry = (mimeType: string): ThreadEntry =>
		({
			seq: 1,
			type: 'user.message',
			payload: {
				text: 'see attached',
				submittedBy: 'User',
				attachments: [{ fileId: 'f1', fileName: 'notes.txt', mimeType, sizeBytes: 12 }]
			}
		}) as unknown as ThreadEntry;

	it('in the browser downloads a file through its link', async () => {
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: null, client: 'web' });
		const share = vi.fn(() => Promise.resolve());
		await render(UserMessage, { entry: entry('text/plain'), bridge: { share } });

		const chip = page.getByTestId('attachment-chip');
		await expect
			.element(chip)
			.toHaveAttribute('href', 'http://127.0.0.1:9/api/files/f1?download=true');
		expect(share).not.toHaveBeenCalled();
	});

	it('in a native app hands the file to the bridge, which downloads it with the token (D42)', async () => {
		configureApi({ baseUrl: 'http://127.0.0.1:9', token: 'test-token', client: 'web' });
		const share = vi.fn(() => Promise.resolve());
		await render(UserMessage, { entry: entry('text/plain'), bridge: { share } });

		const chip = page.getByRole('button', { name: /notes\.txt/ });
		await expect.element(chip).toHaveAttribute('data-testid', 'attachment-chip');
		await chip.click();
		expect(share).toHaveBeenCalledWith({ fileId: 'f1' });
	});
});

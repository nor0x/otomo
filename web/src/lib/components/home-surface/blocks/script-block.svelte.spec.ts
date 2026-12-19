import { afterEach, describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { ScriptBlockInfo } from '#lib/home/block-context.ts';
import sdk from '#lib/home/sdk/otomo-block.js?raw';
import BlockHost from '../testing/block-host.test.svelte';

// Spec 26 HD-08, the host side of the block protocol: a frame gets only the scopes its manifest declares, intents it
// did not declare and storage it did not declare are refused, a declared intent reaches the page's host with the
// block's title, and a type the design's packs do not have shows a note. The frame reports to the test through a
// plain postMessage the host ignores (it is not a protocol message).

const urls: string[] = [];
afterEach(() => {
	for (const url of urls.splice(0)) URL.revokeObjectURL(url);
});

function frame(probe: string): string {
	const html = `<!doctype html><html><head><script>${sdk}</script></head><body><script>${probe}</script></body></html>`;
	const url = URL.createObjectURL(new Blob([html], { type: 'text/html' }));
	urls.push(url);
	return url;
}

function info(frameUrl: string, extra: Partial<ScriptBlockInfo> = {}): ScriptBlockInfo {
	return {
		type: 'script:probe',
		ref: 'local/local#probe',
		title: 'Probe',
		data: ['agents'],
		intents: ['notify'],
		storage: false,
		background: 'transparent',
		frameUrl,
		assets: {},
		...extra
	};
}

function report(): Promise<Record<string, unknown>> {
	return new Promise((resolve) => {
		const listener = (event: MessageEvent) => {
			const data = event.data as { probe?: Record<string, unknown> } | null;
			if (data?.probe) {
				window.removeEventListener('message', listener);
				resolve(data.probe);
			}
		};
		window.addEventListener('message', listener);
	});
}

const probe = `
otomo.on('init', async (m) => {
  const out = { scopes: Object.keys(m.data).sort(), instance: m.instanceId, agents: m.data.agents.length };
  const tryIt = async (name, fn) => { try { await fn(); out[name] = 'ok'; } catch (e) { out[name] = e.message; } };
  await tryIt('openUrl', () => otomo.intent('openUrl', { url: 'https://example.com' }));
  await tryIt('storage', () => otomo.storage.get());
  await tryIt('notify', () => otomo.intent('notify', { text: 'Hi' }));
  await tryIt('notifyAgain', () => otomo.intent('notify', { text: 'Again' }));
  parent.postMessage({ probe: out }, '*');
});
otomo.ready();
`;

describe('script block host', () => {
	it('sends only declared scopes, once loaded, and refuses what the manifest does not declare', async () => {
		const notes: string[] = [];
		const done = report();
		const screen = await render(BlockHost, {
			type: 'script:probe',
			// The frame is ready long before the data: init waits for it.
			dataDelayMs: 600,
			scriptBlocks: { 'script:probe': info(frame(probe)) },
			intents: {
				agents: () => [],
				goto: () => {},
				openUrl: () => notes.push('openUrl'),
				copy: () => {},
				notify: (text: string) => notes.push(text)
			}
		});
		const out = await done;
		expect(out).toEqual({
			scopes: ['agents'],
			instance: 'local/local#test/b',
			agents: 2,
			openUrl: 'intent_not_declared',
			storage: 'storage_not_declared',
			notify: 'ok',
			notifyAgain: 'rate_limited'
		});
		expect(notes).toEqual(['Probe: Hi']);
		await expect.element(page.getByTestId('home-script')).toHaveAttribute('data-state', 'ready');
		await screen.unmount();
	});

	it('shows a note for a script block the design does not have', async () => {
		const screen = await render(BlockHost, { type: 'script:nope' });
		await expect.element(page.getByTestId('home-block-note')).toBeInTheDocument();
		await screen.unmount();
	});
});

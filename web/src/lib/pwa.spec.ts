import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

// The web manifest and the push-only service worker in static/ (spec 19 §6.5, UI-14, D55).

const staticDir = fileURLToPath(new URL('../../static/', import.meta.url));
const read = (path: string) => readFileSync(staticDir + path);

type Manifest = {
	id: string;
	name: string;
	short_name: string;
	start_url: string;
	scope: string;
	display: string;
	icons: { src: string; sizes: string; type: string; purpose: string }[];
};

/** Width and height from a PNG's IHDR chunk. */
function pngSize(bytes: Buffer): string {
	expect(bytes.subarray(1, 4).toString('latin1')).toBe('PNG');
	return `${bytes.readUInt32BE(16)}x${bytes.readUInt32BE(20)}`;
}

describe('the web manifest', () => {
	const manifest = JSON.parse(read('manifest.webmanifest').toString('utf8')) as Manifest;

	it('makes the app installable from its own origin', () => {
		expect(manifest).toMatchObject({
			id: '/',
			name: 'otomo',
			short_name: 'otomo',
			start_url: '/',
			scope: '/',
			display: 'standalone'
		});
	});

	it('names icons that exist in the sizes it says', () => {
		const purposes = manifest.icons.map((i) => `${i.sizes} ${i.purpose}`);
		expect(purposes).toEqual(['192x192 any', '512x512 any', '512x512 maskable']);
		for (const icon of manifest.icons) {
			expect(icon.src).toMatch(/^\/icons\/[\w-]+\.png$/);
			expect(icon.type).toBe('image/png');
			expect(pngSize(read(icon.src.slice(1)))).toBe(icon.sizes);
		}
		expect(pngSize(read('icons/apple-touch-icon.png'))).toBe('180x180');
	});
});

describe('the service worker', () => {
	const sw = read('sw.js').toString('utf8');

	it('handles push and notification clicks only, and caches nothing', () => {
		const events = [...sw.matchAll(/addEventListener\(\s*'(\w+)'/g)].map((m) => m[1]);
		expect(events).toEqual(['push', 'notificationclick']);
		expect(sw).not.toMatch(/\bcaches\b|\bCache\b|\bfetch\b|importScripts/);
	});
});

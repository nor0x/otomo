import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { decodeQr, readSvgModules } from '#lib/testing/qr-decode.ts';
import QrCode from './qr-code.svelte';

describe('qr code', () => {
	it('draws the code as one path with a quiet zone', async () => {
		const text = 'otomo://pair?url=aHR0cDovLzE5Mi4xNjguMS4xMDo1Mjgw&code=K7QP-M3XD';
		await render(QrCode, { text, label: 'Pairing link' });

		const svg = page.getByRole('img', { name: 'Pairing link' });
		await expect.element(svg).toBeVisible();
		const element = svg.element() as SVGSVGElement;
		const modules = Number(element.dataset.modules);
		// Version 5 (37 modules) holds this link at error correction M; plus 4 modules of quiet zone on each side.
		expect(modules).toBe(37 + 8);
		expect(element.getAttribute('viewBox')).toBe(`0 0 ${modules} ${modules}`);
		const path = element.querySelector('path')!.getAttribute('d')!;
		// The top-left finder pattern starts right after the quiet zone.
		expect(path.startsWith('M4 4h1v1h-1z')).toBe(true);
		expect(path).not.toMatch(/M[0-3] /);
	});

	it('reads back as the text it was given', async () => {
		const b64 = (text: string) =>
			btoa(text).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
		const texts = [
			// Pairing links with a LAN address, an https name and a long one (version 7+: version information, more blocks).
			`otomo://pair?url=${b64('http://192.168.1.10:5280')}&code=K7QP-M3XD`,
			`otomo://pair?url=${b64('https://otomo.tailnet-1234.ts.net')}&code=ABCD-EFGH`,
			`otomo://pair?url=${b64('https://a-rather-long-host-name.of-some-company.example.com:8443')}&code=WXYZ-2345`,
			'Grüße, otomo'
		];
		for (const text of texts) {
			const screen = await render(QrCode, { text, label: 'Code' });
			const svg = screen.container.querySelector('svg') as SVGSVGElement;
			const decoded = decodeQr(readSvgModules(svg));
			expect(decoded.text).toBe(text);
			expect(decoded.level).toBe('M');
			await screen.unmount();
		}
	});
});

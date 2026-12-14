import { describe, expect, it } from 'vitest';
import { screenUrl } from './browser.ts';

const browser = { baseUrl: '', token: null, client: 'web' };
const native = { baseUrl: 'https://otomo.example:8443/base/', token: 'tok en', client: 'desktop' };

describe('screenUrl', () => {
	it('uses the page origin and the cookie in a browser', () => {
		expect(screenUrl('s1', browser, { protocol: 'https:', host: 'otomo.local' })).toBe(
			'wss://otomo.local/ws/sandboxes/s1/screen'
		);
	});

	it('passes the token as access_token for native apps', () => {
		const url = new URL(screenUrl('s1', native));
		expect(url.protocol).toBe('wss:');
		expect(url.pathname).toBe('/base/ws/sandboxes/s1/screen');
		expect(url.searchParams.get('access_token')).toBe('tok en');
	});
});

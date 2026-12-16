import { describe, expect, it } from 'vitest';
import { isLoopbackUrl, parsePairingLink, serverUrl, suggestProfileName } from './pairing.ts';

const b64 = (text: string) => btoa(text).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');

describe('parsePairingLink', () => {
	it('reads the server URL and code of a QR payload', () => {
		expect(
			parsePairingLink(`otomo://pair?url=${b64('https://otomo.example/otomo')}&code=K7QP-M3XD`)
		).toEqual({ url: 'https://otomo.example/otomo', code: 'K7QP-M3XD' });
		expect(
			parsePairingLink(`  otomo://pair?url=${b64('http://192.168.1.2:5280')}&code=AB12  `)
		).toEqual({
			url: 'http://192.168.1.2:5280',
			code: 'AB12'
		});
	});

	it('refuses everything else', () => {
		for (const text of [
			'https://otomo.example',
			'otomo://open?route=/inbox',
			`otomo://pair?url=${b64('javascript:alert(1)')}&code=K7QP-M3XD`,
			`otomo://pair?url=${b64('https://user:pw@otomo.example')}&code=K7QP-M3XD`,
			`otomo://pair?url=${b64('https://otomo.example')}&code=K7 QP`,
			`otomo://pair?url=${b64('https://otomo.example')}`,
			'otomo://pair?url=%%%&code=K7QP-M3XD',
			'otomo://pair?url=!!&code=K7QP-M3XD',
			'not a link'
		]) {
			expect(parsePairingLink(text), text).toBeNull();
		}
	});
});

describe('serverUrl', () => {
	it('keeps absolute http(s) URLs without a trailing slash', () => {
		expect(serverUrl(' https://otomo.example/ ')).toBe('https://otomo.example');
		expect(serverUrl('http://127.0.0.1:5280')).toBe('http://127.0.0.1:5280');
		expect(serverUrl('https://otomo.example/otomo/')).toBe('https://otomo.example/otomo');
	});

	it('refuses other schemes, user info, queries and fragments', () => {
		for (const text of [
			'ftp://x.example',
			'https://u@x.example',
			'https://x.example/?a=1',
			'https://x.example/#a',
			'x.example'
		]) {
			expect(serverUrl(text), text).toBeNull();
		}
	});
});

describe('suggestProfileName', () => {
	it('uses the host name', () => {
		expect(suggestProfileName('https://otomo.example:8443/x')).toBe('otomo.example');
		expect(suggestProfileName('http://[fd00::1]:5280')).toBe('fd00::1');
	});
});

describe('isLoopbackUrl', () => {
	it('knows the addresses only this machine reaches', () => {
		for (const url of [
			'http://localhost:5280',
			'http://app.localhost',
			'http://127.0.0.1:5280',
			'http://127.1',
			'http://0x7f000001',
			'http://0.0.0.0:5280',
			'http://[::1]:5280',
			'http://[::]',
			'http://[::ffff:127.0.0.1]:5280'
		]) {
			expect(isLoopbackUrl(url), url).toBe(true);
		}
	});

	it('leaves addresses other devices may reach, and non-URLs', () => {
		for (const url of [
			'http://192.168.1.10:5280',
			'http://100.100.77.1:5280',
			'https://otomo.tailnet.ts.net',
			'https://localhost.example.com',
			'http://[fe80::1]',
			'http://[::ffff:192.168.1.10]',
			'not a url'
		]) {
			expect(isLoopbackUrl(url), url).toBe(false);
		}
	});
});

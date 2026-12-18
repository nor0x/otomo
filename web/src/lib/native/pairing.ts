/**
 * Pairing links and profile names for `/connect` (spec 03 §5.6, spec 21 §6.3). A pairing link is the QR payload
 * `otomo://pair?url=<base64url(server URL)>&code=<code>`; it is untrusted text (a scanned code, a pasted link), so it
 * is parsed strictly and only an http(s) URL and a code come out of it. The native side checks both again.
 */

export interface PairingTarget {
	url: string;
	code: string;
}

const codePattern = /^[A-Za-z0-9-]{4,32}$/;

function decodeBase64Url(value: string): string | null {
	if (!/^[A-Za-z0-9_-]+$/.test(value)) return null;
	try {
		const base64 = value.replace(/-/g, '+').replace(/_/g, '/');
		const binary = atob(base64 + '='.repeat((4 - (base64.length % 4)) % 4));
		return new TextDecoder('utf-8', { fatal: true }).decode(
			Uint8Array.from(binary, (c) => c.charCodeAt(0))
		);
	} catch {
		return null;
	}
}

/** An absolute http(s) URL without user info, query or fragment, as `addProfileByPairing` takes it; else null. */
export function serverUrl(text: string): string | null {
	let url: URL;
	try {
		url = new URL(text.trim());
	} catch {
		return null;
	}
	if (url.protocol !== 'http:' && url.protocol !== 'https:') return null;
	if (url.username || url.password || url.search || url.hash || !url.hostname) return null;
	return url.href.replace(/\/+$/, '');
}

/** The server URL and code of a pairing link, or null when `text` is not one. */
export function parsePairingLink(text: string): PairingTarget | null {
	let link: URL;
	try {
		link = new URL(text.trim());
	} catch {
		return null;
	}
	if (link.protocol !== 'otomo:' || link.hostname !== 'pair') return null;
	const encoded = link.searchParams.get('url');
	const code = link.searchParams.get('code');
	if (!encoded || !code || !codePattern.test(code)) return null;
	const decoded = decodeBase64Url(encoded);
	const url = decoded && serverUrl(decoded);
	return url ? { url, code } : null;
}

/** A name for a new profile: the server's host name. */
export function suggestProfileName(url: string): string {
	try {
		return new URL(url).hostname.replace(/^\[|\]$/g, '') || url;
	} catch {
		return url;
	}
}

/**
 * Whether other devices cannot reach `url` because its host is this machine's own (D56): `localhost` and `*.localhost`,
 * `127.0.0.0/8`, `0.0.0.0`, `::1`, `::` and their IPv4-mapped forms. A pairing link with such an address only works on
 * the server's own computer; the server's `PublicBaseUrl` decides the address instead.
 */
export function isLoopbackUrl(url: string): boolean {
	let host: string;
	try {
		host = new URL(url).hostname.toLowerCase().replace(/^\[|\]$/g, '');
	} catch {
		return false;
	}
	if (host === 'localhost' || host.endsWith('.localhost')) return true;
	if (host === '::1' || host === '::' || host === '0.0.0.0') return true;
	// The URL parser writes IPv4 in dotted form and an IPv4-mapped IPv6 address as ::ffff:7f00:1.
	const mapped = /^::ffff:([0-9a-f]{1,4}):[0-9a-f]{1,4}$/.exec(host);
	if (mapped) return parseInt(mapped[1], 16) >> 8 === 127 || parseInt(mapped[1], 16) === 0;
	return /^127\.\d+\.\d+\.\d+$/.test(host);
}

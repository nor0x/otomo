// Avatar seeds (spec 23 §4.1, D65): the string an agent's face comes from. The server validates the same pattern.

export const seedPattern = /^[A-Za-z0-9._-]{1,64}$/;

export function isValidSeed(seed: unknown): seed is string {
	return typeof seed === 'string' && seedPattern.test(seed);
}

const alphabet = '0123456789abcdefghijklmnopqrstuvwxyz';

/** A new random seed: 10 base-36 characters from `crypto.getRandomValues`. */
export function newSeed(): string {
	const bytes = crypto.getRandomValues(new Uint8Array(10));
	// 252 is the largest multiple of 36 below 256; rejecting above it keeps every character equally likely.
	let seed = '';
	while (seed.length < 10) {
		for (const byte of bytes) {
			if (byte < 252 && seed.length < 10) seed += alphabet[byte % 36];
		}
		crypto.getRandomValues(bytes);
	}
	return seed;
}

/** The server's default seed: the agent's ID in `N` format (32 hex digits, no dashes). */
export function idSeed(agentId: string): string {
	return agentId.replaceAll('-', '').toLowerCase();
}

/**
 * The seed to draw: the given one when it is valid, otherwise the face of the agent's ID (an older server sends no
 * seed, and the SPA never draws an invalid one, spec 23 §8).
 */
export function effectiveSeed(seed: string | null | undefined, agentId?: string | null): string {
	if (isValidSeed(seed)) return seed;
	if (agentId) return idSeed(agentId);
	return 'otomo';
}

import { describe, expect, it } from 'vitest';
import { effectiveSeed, idSeed, isValidSeed, newSeed } from './seeds.ts';

describe('avatar seeds', () => {
	it('accepts what the server accepts', () => {
		expect(isValidSeed('ada')).toBe(true);
		expect(isValidSeed('A.b_c-9')).toBe(true);
		expect(isValidSeed('x'.repeat(64))).toBe(true);
		expect(isValidSeed('')).toBe(false);
		expect(isValidSeed('x'.repeat(65))).toBe(false);
		expect(isValidSeed('with space')).toBe(false);
		expect(isValidSeed('<svg>')).toBe(false);
		expect(isValidSeed('ümlaut')).toBe(false);
		expect(isValidSeed(null)).toBe(false);
		expect(isValidSeed(42)).toBe(false);
	});

	it('makes new seeds of 10 base-36 characters', () => {
		const seeds = new Set(Array.from({ length: 200 }, () => newSeed()));
		expect(seeds.size).toBe(200);
		for (const seed of seeds) expect(seed).toMatch(/^[0-9a-z]{10}$/);
	});

	it('falls back to the face of the agent ID', () => {
		const id = '0190D1C2-E3F4-7A5B-8C7D-8E9F0A1B2C3D';
		expect(idSeed(id)).toBe('0190d1c2e3f47a5b8c7d8e9f0a1b2c3d');
		expect(effectiveSeed('ada', id)).toBe('ada');
		expect(effectiveSeed('not valid!', id)).toBe(idSeed(id));
		expect(effectiveSeed(undefined, id)).toBe(idSeed(id));
		expect(effectiveSeed(null, null)).toBe('otomo');
	});
});

import { createHash } from 'node:crypto';
import { describe, expect, it } from 'vitest';
import { Avatomo } from './avatomo.ts';

// Faces are identity (spec 23 §6.1, D64): these five seeds must draw exactly the same SVG in every otomo version. A
// vendored avatomo update that changes a hash here changes faces, and needs a new decision entry.
const pinned: Record<string, { svg: string; base: string }> = {
	ada: { svg: '6d254ba49e710cc08dd903c1ef4c710f9baa60c5864b953cef147557a5019e90', base: '#e3508e' },
	otomo: {
		svg: '3cc5e1995e7584820ed79ad172cd9941a5ce0084ca629255e6384583fee8d90d',
		base: '#e49370'
	},
	'0190d1c2e3f4a5b6c7d8e9f0a1b2c3d4': {
		svg: 'a61779e01cce5ec0afab19878861f1ad29f7f2434890d4157b1dc3ce8f20c7c7',
		base: '#e25059'
	},
	k3x9q2m7pz: {
		svg: 'a1de2fd895563ce1dfcc381d0299f4be0b2578dceca6726bb808d07ca88b564b',
		base: '#d973e1'
	},
	'Researcher.v2': {
		svg: 'cafc56128fcbdfcc77d11c64b5742434310a4976f5b928b25789b3cf9d04a70d',
		base: '#eec045'
	}
};

describe('vendored avatomo', () => {
	it('is version 0.1.0', () => {
		expect(Avatomo.version).toBe('0.1.0');
	});

	it.each(Object.entries(pinned))('draws seed %s exactly as pinned', (seed, expected) => {
		const svg = Avatomo.toSVG(seed);
		expect(createHash('sha256').update(svg).digest('hex')).toBe(expected.svg);
		expect(Avatomo.traits(seed).colors.base).toBe(expected.base);
	});

	it('draws without a DOM and escapes the seed label', () => {
		expect(Avatomo.toSVG('ada')).toMatch(/^<svg /);
		expect(Avatomo.toSVG('a"<b>')).toContain('aria-label="a&quot;&lt;b&gt;"');
	});
});

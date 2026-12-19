import { createHash } from 'node:crypto';
import { describe, expect, it } from 'vitest';
import { Avatomo } from './avatomo.ts';

// Faces are identity (spec 23 §6.1, D64): these five seeds must draw exactly the same SVG in every otomo version. A
// change to avatomo/ that changes a hash here changes faces, and needs a new decision entry (the hashes were last
// moved by D74, for markup changes that drew the same faces).
const pinned: Record<string, { svg: string; base: string }> = {
	ada: { svg: '2eb155ecf4a839d70fcd5a896dde112c5e9ebbc3346d9d6ac594eefbef1b14fd', base: '#e3508e' },
	otomo: {
		svg: 'af0668841a6038144d59eecfed4478cf4a1d09f0e990b58f678e59cc176ea955',
		base: '#e49370'
	},
	'0190d1c2e3f4a5b6c7d8e9f0a1b2c3d4': {
		svg: '024459a3a5cb3159d8ff473f302883db902e67e04aa640be92f65bf4b30e20e4',
		base: '#e25059'
	},
	k3x9q2m7pz: {
		svg: '8ce7571823865494a9659314b9007eb5f1c13cad6cbdc84bd23ff44b1f2f5bad',
		base: '#d973e1'
	},
	'Researcher.v2': {
		svg: '11d46d699f96cf42607369b5cac28e387b148c01654277ca650907f3fde130af',
		base: '#eec045'
	}
};

describe('avatomo', () => {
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

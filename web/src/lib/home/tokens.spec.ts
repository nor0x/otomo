import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { fontFamily, fontStacks, tokenProperties, tokens } from './tokens.ts';

const catalog = JSON.parse(
	readFileSync(
		fileURLToPath(
			new URL('../../../../src/Otomo.Server/Home/Catalog/tokens.json', import.meta.url)
		),
		'utf8'
	)
) as { fonts: string[]; tokens: { name: string; kind: string }[] };

describe('home tokens', () => {
	it('match the server catalog', () => {
		expect(Object.entries(tokens).sort()).toEqual(
			catalog.tokens.map((token) => [token.name, token.kind]).sort()
		);
		expect(Object.keys(fontStacks).sort()).toEqual([...catalog.fonts].sort());
	});

	it('become custom properties', () => {
		expect(
			tokenProperties({
				background: '#120428',
				radius: '2px',
				'font-body': 'inter',
				'font-mono': 'home-font-abc',
				shadow: '0 0 4px red',
				sparkle: 'x'
			})
		).toEqual([
			['--background', '#120428'],
			['--radius', '2px'],
			['--home-font-body', fontStacks.inter],
			['--home-font-mono', `"home-font-abc", ${fontStacks['system-mono']}`],
			['--home-shadow', '0 0 4px red']
		]);
		expect(fontFamily('a"b')).toContain('"ab"');
	});
});

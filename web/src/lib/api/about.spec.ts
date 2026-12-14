import { describe, expect, it } from 'vitest';
import { filterPackages, type ThirdPartyPackage } from './about.ts';

const pkg = (name: string, license: string): ThirdPartyPackage => ({
	ecosystem: 'npm',
	name,
	version: '1.0.0',
	license,
	url: `https://example.com/${name}`,
	hasText: true
});

describe('filterPackages (spec 20 ST-10)', () => {
	const packages = [pkg('marked', 'MIT'), pkg('Cronos', 'MIT'), pkg('vega', 'BSD-3-Clause')];

	it('keeps everything without a search', () => {
		expect(filterPackages(packages, '  ')).toEqual(packages);
	});

	it('matches names and licenses, ignoring case', () => {
		expect(filterPackages(packages, 'cron').map((p) => p.name)).toEqual(['Cronos']);
		expect(filterPackages(packages, 'bsd').map((p) => p.name)).toEqual(['vega']);
		expect(filterPackages(packages, 'mit').map((p) => p.name)).toEqual(['marked', 'Cronos']);
	});
});

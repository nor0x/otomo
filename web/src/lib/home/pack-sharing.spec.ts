import { describe, expect, it } from 'vitest';
import { blockAccess, isName, isSemVer, toName } from './pack-sharing.ts';

describe('pack sharing helpers', () => {
	it('makes names from titles', () => {
		expect(toName('  Neon Wall! ')).toBe('neon-wall');
		expect(toName('---')).toBe('');
		expect(toName('x'.repeat(60))).toHaveLength(40);
		expect(isName('neon-wall')).toBe(true);
		expect(isName('-neon')).toBe(false);
		expect(isName('Neon')).toBe(false);
	});

	it('checks SemVer versions', () => {
		expect(isSemVer('1.0.0')).toBe(true);
		expect(isSemVer('1.2.0-beta.1')).toBe(true);
		expect(isSemVer('01.0.0')).toBe(false);
		expect(isSemVer('1.0')).toBe(false);
	});

	it('says what a script block can see and ask for in plain words', () => {
		expect(
			blockAccess({
				name: 'radar',
				title: 'Agent radar',
				data: ['agents', 'delegations', 'future'],
				intents: ['navigate', 'compose'],
				storage: true
			})
		).toEqual([
			'Agent radar can see: your agents and their status, delegations, future.',
			'It can ask to: open pages, fill in the composer.',
			'It keeps a little storage of its own.'
		]);
		expect(
			blockAccess({ name: 'clock', title: 'Clock', data: [], intents: [], storage: false })
		).toEqual(['Clock sees none of your data.']);
	});
});

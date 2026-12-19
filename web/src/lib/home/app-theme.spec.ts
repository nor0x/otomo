import { describe, expect, it } from 'vitest';
import type { AppTheme } from '#lib/api/home.ts';
import { normalizeAppearance } from '#lib/state/preferences.svelte.ts';
import { appliedAppTheme, chosenAppTheme } from './app-theme.svelte.ts';

function theme(
	ref: string,
	scheme: string,
	light: Record<string, string> | null,
	dark: Record<string, string> | null
): AppTheme {
	return {
		ref,
		title: ref,
		packKey: ref.split('#')[0],
		packTitle: 'Pack',
		theme: { ref, title: ref, scheme, light, dark, background: null, fonts: [], appWide: true }
	};
}

const ocean = theme('local/local#ocean', 'dark', null, {
	background: '#0b1d2a',
	'font-body': 'inter'
});
const paper = theme('ana/paper#paper', 'both', { background: '#fff' }, { background: '#111' });

describe('app theme', () => {
	it('applies only a listed choice, and nothing in safe mode', () => {
		expect(chosenAppTheme([ocean, paper], 'ana/paper#paper', false)).toBe(paper);
		expect(chosenAppTheme([ocean, paper], 'ana/paper#paper', true)).toBeNull();
		expect(chosenAppTheme([ocean], 'ana/paper#paper', false)).toBeNull();
		expect(chosenAppTheme([ocean], null, false)).toBeNull();
	});

	it('takes the tokens of the scheme the theme has, or of the app mode', () => {
		const dark = appliedAppTheme(ocean, false);
		expect(dark.scheme).toBe('dark');
		expect(dark.properties).toContainEqual(['--background', '#0b1d2a']);
		expect(dark.fonts.body).toBe(true);
		expect(appliedAppTheme(paper, false)).toMatchObject({
			scheme: null,
			properties: [['--background', '#fff']]
		});
		expect(appliedAppTheme(paper, true).properties).toEqual([['--background', '#111']]);
	});

	it('keeps an app theme reference in the appearance and drops anything else', () => {
		expect(normalizeAppearance({ appTheme: 'local/local#ocean' }).appTheme).toBe(
			'local/local#ocean'
		);
		expect(normalizeAppearance({ appTheme: 'ocean' }).appTheme).toBeNull();
		expect(normalizeAppearance({}).appTheme).toBeNull();
	});
});

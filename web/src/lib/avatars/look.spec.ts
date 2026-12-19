import { describe, expect, it } from 'vitest';
import { avatarLookOptions, fallbackInks, lookKey, takesOutline } from './look.ts';

const inks = fallbackInks.light;

describe('avatar look', () => {
	it('keeps the agent colors for shaded and flat, outlined in the text color when asked', () => {
		expect(avatarLookOptions('shaded', false, inks)).toEqual({
			look: 'shaded',
			color: undefined,
			paper: undefined,
			line: undefined
		});
		expect(avatarLookOptions('flat', true, inks)).toEqual({
			look: 'flat',
			color: undefined,
			paper: undefined,
			line: inks.foreground
		});
	});

	it('draws Ink and Line in the accent, with their own lines', () => {
		expect(avatarLookOptions('mono', true, inks)).toEqual({
			look: 'mono',
			color: inks.accentForeground,
			paper: undefined,
			line: undefined
		});
		expect(avatarLookOptions('outline', false, fallbackInks.dark)).toEqual({
			look: 'outline',
			color: fallbackInks.dark.accentForeground,
			paper: fallbackInks.dark.accent,
			line: undefined
		});
		expect(takesOutline('shaded') && takesOutline('flat')).toBe(true);
		expect(takesOutline('mono') || takesOutline('outline')).toBe(false);
	});

	it('keys looks apart', () => {
		const keys = (['shaded', 'flat', 'mono', 'outline'] as const).flatMap((look) =>
			[false, true].flatMap((outline) =>
				[fallbackInks.light, fallbackInks.dark].map((theme) =>
					lookKey(avatarLookOptions(look, outline, theme))
				)
			)
		);
		// shaded and flat without an outline are the same in every theme; the rest follow the theme.
		expect(new Set(keys).size).toBe(2 + 2 * 2 + 2 * 2);
		expect(lookKey({})).toBe(lookKey(avatarLookOptions('shaded', false, inks)));
	});
});

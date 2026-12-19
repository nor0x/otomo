import type { AvatarLook } from '#lib/state/preferences.svelte.ts';
import type { AvatomoLookOptions } from './avatomo.ts';

// The avatar look preference (spec 23 §6.3) as avatomo's look options, in the app's own colors. shaded and flat keep
// each agent's colors, with an optional outline in the theme's text color; Ink (mono) is drawn in the accent's deep
// tone and Line (outline) in that tone on the accent's tint, the colors of a selected control.

/** Theme colors as hex (`theme-inks.svelte.ts` reads them from the page). */
export interface AvatarInks {
	foreground: string;
	accent: string;
	accentForeground: string;
}

/** The default theme's inks (violet accent), for when the page's tokens cannot be read. */
export const fallbackInks: Record<'light' | 'dark', AvatarInks> = {
	light: { foreground: '#14161b', accent: '#e5efff', accentForeground: '#1b3478' },
	dark: { foreground: '#edeef2', accent: '#1d2842', accentForeground: '#cbdeff' }
};

export type AvatarLookOptions = Required<Pick<AvatomoLookOptions, 'look'>> &
	Pick<AvatomoLookOptions, 'color' | 'paper' | 'line'>;

/** Every look key is set (unused ones undefined), so switching a living avatar's look leaves nothing behind. */
export function avatarLookOptions(
	look: AvatarLook,
	outline: boolean,
	inks: AvatarInks
): AvatarLookOptions {
	switch (look) {
		case 'mono':
			return { look, color: inks.accentForeground, paper: undefined, line: undefined };
		case 'outline':
			return { look, color: inks.accentForeground, paper: inks.accent, line: undefined };
		default:
			return {
				look,
				color: undefined,
				paper: undefined,
				line: outline ? inks.foreground : undefined
			};
	}
}

/** Whether the outline option changes this look (mono and outline draw their own lines). */
export function takesOutline(look: AvatarLook): boolean {
	return look === 'shaded' || look === 'flat';
}

/** A short key for a look, for caches. */
export function lookKey(options: AvatomoLookOptions): string {
	return [
		options.look ?? 'shaded',
		options.color ?? '',
		options.paper ?? '',
		options.line ?? ''
	].join('/');
}

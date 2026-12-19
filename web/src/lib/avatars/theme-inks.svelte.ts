import { createSubscriber } from 'svelte/reactivity';
import { toRgb } from '#lib/home/contrast.ts';
import { fallbackInks, type AvatarInks } from './look.ts';

// The theme colors the Ink, Line and outlined avatar looks are drawn in (spec 23 §6.3), read from the page's tokens so
// they follow light and dark, the accent and an app theme. Static avatars are `data:` images, which cannot inherit
// CSS, so the colors are resolved to hex here. They change when <html>'s class (the scheme) or style (the accent hue,
// an app theme's tokens) changes.

const tokens: Record<keyof AvatarInks, string> = {
	foreground: '--foreground',
	accent: '--accent',
	accentForeground: '--accent-foreground'
};

const hex = (rgb: [number, number, number]) =>
	'#' + rgb.map((v) => v.toString(16).padStart(2, '0')).join('');

function read(): AvatarInks {
	const root = document.documentElement;
	const style = getComputedStyle(root);
	const fallback = root.classList.contains('dark') ? fallbackInks.dark : fallbackInks.light;
	const inks = { ...fallback };
	for (const key of Object.keys(tokens) as (keyof AvatarInks)[]) {
		const rgb = toRgb(style.getPropertyValue(tokens[key]).trim());
		if (rgb) inks[key] = hex(rgb);
	}
	return inks;
}

const same = (a: AvatarInks | null, b: AvatarInks) =>
	!!a &&
	a.foreground === b.foreground &&
	a.accent === b.accent &&
	a.accentForeground === b.accentForeground;

class ThemeInks {
	#value: AvatarInks | null = null;
	readonly #subscribe = createSubscriber((update) => {
		const observer = new MutationObserver(() => {
			const next = read();
			if (same(this.#value, next)) return;
			this.#value = next;
			update();
		});
		observer.observe(document.documentElement, {
			attributes: true,
			attributeFilter: ['class', 'style']
		});
		return () => {
			observer.disconnect();
			this.#value = null;
		};
	});

	/** The current inks; followed live inside effects and deriveds. */
	get current(): AvatarInks {
		if (typeof document === 'undefined') return fallbackInks.light;
		this.#subscribe();
		return (this.#value ??= read());
	}
}

export const themeInks = new ThemeInks();

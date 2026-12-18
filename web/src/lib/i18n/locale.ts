import en from './en.json';

/**
 * The SPA's languages (spec 19 §6.6, UI-14). v1 ships English only; the seam is here so a translation is one file.
 * To add a language: put `<code>.json` next to `en.json` (the same keys, the same `{placeholders}`, plural forms as
 * that language's `Intl.PluralRules` needs them), import it below, and add the code to `locales` and `catalogs`.
 * `catalog.spec.ts` checks every catalog against `en.json`.
 */
export const locales = ['en'] as const;
export type Locale = (typeof locales)[number];
export const defaultLocale: Locale = 'en';

export type Catalog = Readonly<Record<string, string>>;
export const catalogs: Readonly<Record<Locale, Catalog>> = { en };

let current: Locale = defaultLocale;

/** The language texts are shown in. */
export function getLocale(): Locale {
	return current;
}

/** The first supported language of the user's list (`navigator.languages`), matched by its primary subtag. */
export function resolveLocale(
	preferred: readonly string[],
	supported: readonly string[] = locales
): string {
	for (const tag of preferred) {
		const lower = tag.toLowerCase();
		const exact = supported.find((l) => l.toLowerCase() === lower);
		if (exact) return exact;
		const primary = supported.find((l) => l.toLowerCase() === lower.split('-')[0]);
		if (primary) return primary;
	}
	return supported[0] ?? defaultLocale;
}

/** Picks the language for this page from the browser's list and sets `<html lang>` to it. */
export function startLocale(preferred: readonly string[] = navigator.languages): Locale {
	current = resolveLocale(preferred) as Locale;
	document.documentElement.lang = current;
	return current;
}

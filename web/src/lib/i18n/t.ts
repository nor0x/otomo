import en from './en.json';
import { catalogs, getLocale, type Catalog } from './locale.ts';

type CatalogKey = keyof typeof en;
type PluralKey = Extract<CatalogKey, `${string}#${string}`>;
type PluralBase<K> = K extends `${infer Base}#${string}` ? Base : never;

/** A text's key: a plain key of `en.json`, or the base of a plural group (`key#one`, `key#other`, …). */
export type MessageKey = Exclude<CatalogKey, PluralKey> | PluralBase<PluralKey>;

const english: Catalog = en;
const pluralRules = new Map<string, Intl.PluralRules>();

function rules(locale: string): Intl.PluralRules {
	let r = pluralRules.get(locale);
	if (!r) pluralRules.set(locale, (r = new Intl.PluralRules(locale)));
	return r;
}

function lookup(catalog: Catalog, key: string, count: unknown, locale: string): string | undefined {
	if (key in catalog) return catalog[key];
	if (typeof count !== 'number') return catalog[`${key}#other`];
	return catalog[`${key}#${rules(locale).select(count)}`] ?? catalog[`${key}#other`];
}

/**
 * Translates a key (spec 19 §6.6). `{name}` placeholders are replaced from `values`. A key with plural forms
 * (`key#one`, `key#other`, … in the catalog) picks its form by `values.count` with the language's plural rules.
 * A key the active language lacks falls back to English; unknown keys return the key itself, so missing strings
 * are visible, not blank.
 */
export function t(key: MessageKey, values?: Record<string, string | number>): string {
	const locale = getLocale();
	const count = values?.count;
	const template =
		lookup(catalogs[locale], key, count, locale) ?? lookup(english, key, count, 'en') ?? key;
	if (!values) return template;
	return template.replace(/\{(\w+)\}/g, (match, name: string) =>
		name in values ? String(values[name]) : match
	);
}

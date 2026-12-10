import en from './en.json';

export type MessageKey = keyof typeof en;

const messages: Record<string, string> = en;

/**
 * Translates a key (spec 19 §6.6). `{name}` placeholders are replaced from `values`.
 * Unknown keys return the key itself so missing strings are visible, not blank.
 */
export function t(key: MessageKey, values?: Record<string, string | number>): string {
	const template = messages[key] ?? key;
	if (!values) return template;
	return template.replace(/\{(\w+)\}/g, (match, name: string) =>
		name in values ? String(values[name]) : match
	);
}

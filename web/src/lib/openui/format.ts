/** Value formats of `Column` and `@Format` (spec 27 §4.3), in the user's locale. */
export const valueFormats = ['text', 'number', 'currency', 'percent', 'date', 'datetime'] as const;
export type ValueFormat = (typeof valueFormats)[number];

function locale(): string | undefined {
	return typeof navigator === 'undefined' ? undefined : navigator.language;
}

function toNumber(value: unknown): number | null {
	if (typeof value === 'number') return Number.isFinite(value) ? value : null;
	if (typeof value === 'string' && value.trim() !== '') {
		const n = Number(value);
		return Number.isFinite(n) ? n : null;
	}
	return null;
}

/** Plain text for any value: objects as JSON. */
export function asText(value: unknown): string {
	if (value === null || value === undefined) return '';
	if (typeof value === 'object') return JSON.stringify(value);
	// eslint-disable-next-line @typescript-eslint/no-base-to-string -- objects are handled above
	return String(value);
}

function toDate(value: unknown): Date | null {
	if (typeof value !== 'string' && typeof value !== 'number') return null;
	const d = new Date(value);
	return Number.isNaN(d.getTime()) ? null : d;
}

/**
 * Formats a value; anything that does not fit the format comes back as plain text. `currency` has no currency
 * code in OpenUI programs, so it uses USD, like the usage pages.
 */
export function formatValue(
	value: unknown,
	format: ValueFormat | undefined,
	currency = 'USD'
): string {
	if (value === null || value === undefined) return '';
	switch (format) {
		case 'number': {
			const n = toNumber(value);
			return n === null ? asText(value) : new Intl.NumberFormat(locale()).format(n);
		}
		case 'currency': {
			const n = toNumber(value);
			return n === null
				? asText(value)
				: new Intl.NumberFormat(locale(), { style: 'currency', currency }).format(n);
		}
		case 'percent': {
			const n = toNumber(value);
			return n === null
				? asText(value)
				: new Intl.NumberFormat(locale(), { style: 'percent', maximumFractionDigits: 1 }).format(n);
		}
		case 'date': {
			const d = toDate(value);
			return d === null
				? asText(value)
				: new Intl.DateTimeFormat(locale(), { dateStyle: 'medium' }).format(d);
		}
		case 'datetime': {
			const d = toDate(value);
			return d === null
				? asText(value)
				: new Intl.DateTimeFormat(locale(), { dateStyle: 'medium', timeStyle: 'short' }).format(d);
		}
		default:
			return asText(value);
	}
}

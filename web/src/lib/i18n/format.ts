/**
 * Dates, times and numbers for display (spec 19 §6.6, UI-14). Every place that formats one for the user goes through
 * here, so the locale is decided once. In v1 that is the browser's own regional setting (`undefined`), as before,
 * while texts are English; a translation can later pass its language here.
 */

type DateInput = string | number | Date;

/** The locale for dates and numbers: the browser's regional setting. */
export function formatLocale(): string | undefined {
	return undefined;
}

function toDate(value: DateInput): Date {
	return value instanceof Date ? value : new Date(value);
}

/** Date and time, e.g. "16/12/2026, 19:05:12" (the browser's default form, or `options`). */
export function formatDateTime(value: DateInput, options?: Intl.DateTimeFormatOptions): string {
	return toDate(value).toLocaleString(formatLocale(), options);
}

/** The date only. */
export function formatDate(value: DateInput, options?: Intl.DateTimeFormatOptions): string {
	return toDate(value).toLocaleDateString(formatLocale(), options);
}

/** The time only. */
export function formatTime(value: DateInput, options?: Intl.DateTimeFormatOptions): string {
	return toDate(value).toLocaleTimeString(formatLocale(), options);
}

/** A reusable date formatter, for lists that format many values. */
export function dateTimeFormat(options?: Intl.DateTimeFormatOptions): Intl.DateTimeFormat {
	return new Intl.DateTimeFormat(formatLocale(), options);
}

/** A number with the locale's grouping, e.g. "12,345". */
export function formatNumber(value: number, options?: Intl.NumberFormatOptions): string {
	return value.toLocaleString(formatLocale(), options);
}

/** A reusable number formatter. */
export function numberFormat(options?: Intl.NumberFormatOptions): Intl.NumberFormat {
	return new Intl.NumberFormat(formatLocale(), options);
}

const relative = new Intl.RelativeTimeFormat(formatLocale(), { numeric: 'auto', style: 'short' });

const steps: [Intl.RelativeTimeFormatUnit, number][] = [
	['second', 60],
	['minute', 60],
	['hour', 24],
	['day', 7],
	['week', 4.35],
	['month', 12],
	['year', Infinity]
];

/** A short relative time ("5 min. ago") for an ISO timestamp. */
export function ago(iso: string, now: number = Date.now()): string {
	let value = (Date.parse(iso) - now) / 1000;
	for (const [unit, size] of steps) {
		if (Math.abs(value) < size) return relative.format(Math.round(value), unit);
		value /= size;
	}
	return '';
}

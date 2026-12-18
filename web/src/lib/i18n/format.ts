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

type DurationUnit = 'millisecond' | 'second' | 'minute' | 'hour';

function unit(value: number, name: DurationUnit, fractionDigits = 0): string {
	return numberFormat({
		style: 'unit',
		unit: name,
		unitDisplay: 'short',
		minimumFractionDigits: fractionDigits,
		maximumFractionDigits: fractionDigits
	}).format(value);
}

/** Two units side by side, as the locale writes them ("3 min, 5 sec" or "3 min 5 sec"). */
function pair(first: string, second: string): string {
	return new Intl.ListFormat(formatLocale(), { type: 'unit', style: 'narrow' }).format([
		first,
		second
	]);
}

/**
 * A duration in milliseconds with the locale's short unit names (UI-14): in English "320 ms", "4.2 sec", "3 min 5 sec",
 * "2 hr 4 min"; "–" when there is none.
 */
export function formatDuration(ms: number | null | undefined): string {
	if (ms === null || ms === undefined || !Number.isFinite(ms)) return '–';
	if (ms < 1000) return unit(Math.round(ms), 'millisecond');
	const seconds = ms / 1000;
	if (seconds < 10) return unit(Math.round(seconds * 10) / 10, 'second', 1);
	const total = Math.round(seconds);
	if (total < 60) return unit(total, 'second');
	const minutes = Math.floor(total / 60);
	if (minutes < 60) return pair(unit(minutes, 'minute'), unit(total % 60, 'second'));
	return pair(unit(Math.floor(minutes / 60), 'hour'), unit(minutes % 60, 'minute'));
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

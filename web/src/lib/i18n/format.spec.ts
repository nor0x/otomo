import { describe, expect, it } from 'vitest';
import { ago, formatDateTime, formatDuration, formatNumber, formatLocale } from './format.ts';

describe('format', () => {
	it('uses the browser regional setting in v1', () => {
		expect(formatLocale()).toBeUndefined();
		const at = '2026-12-16T10:05:00Z';
		expect(formatDateTime(at)).toBe(new Date(at).toLocaleString());
		expect(formatNumber(12345)).toBe((12345).toLocaleString());
	});

	it('formats relative times', () => {
		const now = Date.parse('2026-12-16T12:00:00Z');
		const relative = new Intl.RelativeTimeFormat(undefined, { numeric: 'auto', style: 'short' });
		expect(ago('2026-12-16T11:55:00Z', now)).toBe(relative.format(-5, 'minute'));
		expect(ago('2026-12-14T12:00:00Z', now)).toBe(relative.format(-2, 'day'));
	});

	it("formats durations with the locale's unit names", () => {
		const unit = (value: number, name: string, digits = 0) =>
			new Intl.NumberFormat(undefined, {
				style: 'unit',
				unit: name,
				unitDisplay: 'short',
				minimumFractionDigits: digits,
				maximumFractionDigits: digits
			}).format(value);
		const pair = (a: string, b: string) =>
			new Intl.ListFormat(undefined, { type: 'unit', style: 'narrow' }).format([a, b]);
		expect(formatDuration(320)).toBe(unit(320, 'millisecond'));
		expect(formatDuration(4_200)).toBe(unit(4.2, 'second', 1));
		expect(formatDuration(4_000)).toBe(unit(4, 'second', 1));
		expect(formatDuration(42_000)).toBe(unit(42, 'second'));
		expect(formatDuration(185_000)).toBe(pair(unit(3, 'minute'), unit(5, 'second')));
		// 59.6 s rounds up to a full minute rather than "60 sec".
		expect(formatDuration(119_600)).toBe(pair(unit(2, 'minute'), unit(0, 'second')));
		expect(formatDuration(7_440_000)).toBe(pair(unit(2, 'hour'), unit(4, 'minute')));
		expect(formatDuration(null)).toBe('–');
		expect(formatDuration(Number.NaN)).toBe('–');
	});
});

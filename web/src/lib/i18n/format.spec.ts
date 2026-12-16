import { describe, expect, it } from 'vitest';
import { ago, formatDateTime, formatNumber, formatLocale } from './format.ts';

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
});

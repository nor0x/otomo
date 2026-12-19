import { describe, expect, it } from 'vitest';
import { asText, formatValue } from './format.ts';

describe('formatValue', () => {
	it('formats numbers, currency and percent, and keeps text it cannot read', () => {
		expect(formatValue(1234.5, 'number')).toMatch(/1.?234[.,]5/);
		expect(formatValue('12', 'currency')).toContain('12');
		expect(formatValue(0.25, 'percent')).toContain('25');
		expect(formatValue('soon', 'number')).toBe('soon');
		expect(formatValue('not a date', 'date')).toBe('not a date');
	});

	it('writes objects as JSON and nothing for null', () => {
		expect(formatValue({ a: 1 }, 'text')).toBe('{"a":1}');
		expect(formatValue(null, 'number')).toBe('');
		expect(asText([1, 2])).toBe('[1,2]');
	});
});

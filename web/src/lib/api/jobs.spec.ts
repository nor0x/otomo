import { describe, expect, it } from 'vitest';
import { clock, cronOf, curlExample, isTerminalJobRun, parseClock, presetOf } from './jobs.ts';

describe('cron presets', () => {
	it('builds expressions from presets', () => {
		expect(cronOf({ kind: 'hourly', minute: 15 })).toBe('15 * * * *');
		expect(cronOf({ kind: 'daily', hour: 8, minute: 0 })).toBe('0 8 * * *');
		expect(cronOf({ kind: 'weekdays', hour: 7, minute: 30 })).toBe('30 7 * * 1-5');
		expect(cronOf({ kind: 'weekly', day: 0, hour: 18, minute: 5 })).toBe('5 18 * * 0');
		expect(cronOf({ kind: 'custom', expression: ' */5 * * * * ' })).toBe('*/5 * * * *');
	});

	it('reads presets back and keeps anything else raw', () => {
		expect(presetOf('15 * * * *')).toEqual({ kind: 'hourly', minute: 15 });
		expect(presetOf('0 8 * * *')).toEqual({ kind: 'daily', hour: 8, minute: 0 });
		expect(presetOf('30 7 * * 1-5')).toEqual({ kind: 'weekdays', hour: 7, minute: 30 });
		expect(presetOf('0 9 * * MON-FRI')).toEqual({ kind: 'weekdays', hour: 9, minute: 0 });
		expect(presetOf('5 18 * * 7')).toEqual({ kind: 'weekly', day: 0, hour: 18, minute: 5 });
		for (const raw of ['*/5 * * * *', '0 8 1 * *', '0 8 * * 1,3', '0 25 * * *', '0 8 * *']) {
			expect(presetOf(raw)).toEqual({ kind: 'custom', expression: raw });
		}
	});

	it('round-trips every preset', () => {
		for (const expression of ['0 * * * *', '59 23 * * *', '0 0 * * 1-5', '45 6 * * 3']) {
			expect(cronOf(presetOf(expression))).toBe(expression);
		}
	});

	it('converts times of day', () => {
		expect(clock(8, 5)).toBe('08:05');
		expect(parseClock('08:05')).toEqual({ hour: 8, minute: 5 });
		expect(parseClock('23:59:00')).toEqual({ hour: 23, minute: 59 });
		expect(parseClock('24:00')).toBeNull();
		expect(parseClock('')).toBeNull();
	});
});

describe('job helpers', () => {
	it('knows which run states are final', () => {
		expect(isTerminalJobRun('Queued')).toBe(false);
		expect(isTerminalJobRun('Running')).toBe(false);
		expect(isTerminalJobRun('Skipped')).toBe(true);
		expect(isTerminalJobRun('Failed')).toBe(true);
	});

	it('writes a curl example with a delivery ID', () => {
		const curl = curlExample('https://otomo.test/api/hooks/j/t');
		expect(curl).toContain("curl -X POST 'https://otomo.test/api/hooks/j/t'");
		expect(curl).toContain('X-Otomo-Delivery');
		expect(curl).toContain('Content-Type: application/json');
	});
});

import { describe, expect, it } from 'vitest';
import type { Job, JobTrigger } from '#lib/api/jobs.ts';
import { describeCron, describeTrigger, describeTriggers } from './describe.ts';

function trigger(partial: Partial<JobTrigger>): JobTrigger {
	return {
		id: crypto.randomUUID(),
		kind: 'Cron',
		cronExpression: null,
		timeZone: null,
		enabled: true,
		nextFireAt: null,
		lastFiredAt: null,
		createdAt: '2026-12-14T00:00:00Z',
		webhookUrl: null,
		...partial
	};
}

describe('schedule words', () => {
	it('describes presets and raw expressions', () => {
		expect(describeCron('0 8 * * 1-5')).toBe('Weekdays 08:00');
		expect(describeCron('30 6 * * *')).toBe('Daily 06:30');
		expect(describeCron('5 * * * *')).toBe('Every hour at :05');
		expect(describeCron('0 9 * * 1')).toBe('Mondays 09:00');
		expect(describeCron('*/10 * * * *')).toBe('Cron */10 * * * *');
	});

	it('names the zone of a schedule', () => {
		expect(
			describeTrigger(trigger({ cronExpression: '0 8 * * 1-5', timeZone: 'Europe/Berlin' }))
		).toBe('Weekdays 08:00 Europe/Berlin');
		expect(describeTrigger(trigger({ cronExpression: '0 8 * * *' }))).toBe(
			'Daily 08:00 (workspace time)'
		);
	});

	it('lists only enabled triggers', () => {
		const job = {
			triggers: [
				trigger({ cronExpression: '0 8 * * *', timeZone: 'UTC' }),
				trigger({ kind: 'Webhook' }),
				trigger({ kind: 'Manual', enabled: false })
			]
		} as unknown as Job;
		expect(describeTriggers(job)).toBe('Daily 08:00 UTC · Webhook');
		expect(describeTriggers({ triggers: [] } as unknown as Job)).toBe('Manual only');
	});
});

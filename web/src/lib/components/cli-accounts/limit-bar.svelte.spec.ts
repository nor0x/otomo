import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { LimitWindow } from '#lib/api/cli-accounts.ts';
import LimitBar from './limit-bar.svelte';

const now = Date.parse('2026-12-20T21:00:00Z');

function window(overrides: Partial<LimitWindow> = {}): LimitWindow {
	return {
		key: 'five_hour',
		label: '5-hour',
		durationMinutes: 300,
		usedPercent: 42,
		resetsAt: '2026-12-20T23:10:00Z',
		state: 'Ok',
		observedAt: '2026-12-20T20:55:00Z',
		source: 'Run',
		...overrides
	};
}

describe('limit bar', () => {
	it('shows the used share, the reset time and fills the bar', async () => {
		const screen = await render(LimitBar, { window: window(), now });
		const meter = page.getByRole('meter', { name: '5-hour' });
		await expect.element(meter).toHaveAttribute('aria-valuenow', '42');
		const bar = screen.container.querySelector('[data-testid="limit-bar"]') as HTMLElement;
		expect(bar.textContent).toContain('42% used');
		expect(bar.textContent).toMatch(/resets in 2 hr/);
		expect(bar.dataset.tone).toBe('ok');
		expect((meter.element().firstElementChild as HTMLElement).style.width).toBe('42%');
	});

	it('warns at the account threshold and shows a reached window as full', async () => {
		const warn = await render(LimitBar, {
			window: window({ usedPercent: 92 }),
			now,
			warnAtPercent: 90
		});
		expect(
			(warn.container.querySelector('[data-testid="limit-bar"]') as HTMLElement).dataset.tone
		).toBe('warning');

		const reached = await render(LimitBar, {
			window: window({ key: 'seven_day', label: 'Weekly', usedPercent: null, state: 'Reached' }),
			now
		});
		expect(
			(reached.container.querySelector('[data-key="seven_day"]') as HTMLElement).dataset.tone
		).toBe('reached');
		await expect
			.element(page.getByRole('meter', { name: 'Weekly' }))
			.toHaveAttribute('aria-valuenow', '100');
		await expect.element(page.getByText('Limit reached')).toBeVisible();
	});

	it('leaves out a reset time that has passed', async () => {
		await render(LimitBar, { window: window({ resetsAt: '2026-12-20T20:00:00Z' }), now });
		await expect.element(page.getByText('42% used')).toBeVisible();
		expect(page.getByText(/resets/).elements()).toHaveLength(0);
	});
});

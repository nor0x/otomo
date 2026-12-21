import { afterEach, describe, expect, it, vi } from 'vitest';
import type { AppUpdateState } from './bridge.ts';
import { AppUpdateWatch, busyPollMs, idlePollMs } from './app-update.svelte.ts';

const base: AppUpdateState = {
	support: 'supported',
	currentVersion: '0.2.0',
	automatic: true,
	status: 'idle',
	availableVersion: null,
	progress: null,
	checkedAt: null,
	releaseUrl: null,
	releaseNotes: null
};

function bridge(states: Array<Partial<AppUpdateState>>) {
	let reads = 0;
	const fake = {
		getAppUpdate: vi.fn(() => {
			const next = states[Math.min(reads, states.length - 1)];
			reads++;
			return Promise.resolve({ ...base, ...next });
		}),
		checkForAppUpdate: vi.fn(() => Promise.resolve({ ...base, status: 'checking' as const })),
		setAppUpdateAutomatic: vi.fn(),
		applyAppUpdate: vi.fn(() => Promise.resolve())
	};
	return fake;
}

describe('app update watch', () => {
	afterEach(() => vi.useRealTimers());

	it('reads every 5 minutes while idle and every second while busy', async () => {
		vi.useFakeTimers();
		const fake = bridge([
			{ status: 'idle' },
			{ status: 'downloading', progress: 3 },
			{ status: 'ready' }
		]);
		const watch = new AppUpdateWatch(fake);
		const stop = watch.start();
		await vi.advanceTimersByTimeAsync(0);
		expect(fake.getAppUpdate).toHaveBeenCalledTimes(1);

		await vi.advanceTimersByTimeAsync(idlePollMs);
		expect(watch.state?.status).toBe('downloading');
		await vi.advanceTimersByTimeAsync(busyPollMs);
		expect(watch.state?.status).toBe('ready');
		expect(fake.getAppUpdate).toHaveBeenCalledTimes(3);

		stop();
		await vi.advanceTimersByTimeAsync(idlePollMs * 2);
		expect(fake.getAppUpdate).toHaveBeenCalledTimes(3);
	});

	it('reads once outside the desktop apps and stops', async () => {
		vi.useFakeTimers();
		const fake = bridge([{ support: 'unavailable' }]);
		const watch = new AppUpdateWatch(fake);
		watch.start();
		await vi.advanceTimersByTimeAsync(idlePollMs * 3);
		expect(fake.getAppUpdate).toHaveBeenCalledTimes(1);
	});

	it('shares one schedule between the card and the banner', async () => {
		vi.useFakeTimers();
		const fake = bridge([{ status: 'idle' }]);
		const watch = new AppUpdateWatch(fake);
		const stopCard = watch.start();
		const stopBanner = watch.start();
		await vi.advanceTimersByTimeAsync(idlePollMs);
		expect(fake.getAppUpdate).toHaveBeenCalledTimes(2);
		stopCard();
		await vi.advanceTimersByTimeAsync(idlePollMs);
		expect(fake.getAppUpdate).toHaveBeenCalledTimes(3);
		stopBanner();
	});

	it('keeps the error code of a refused action', async () => {
		const fake = bridge([{ status: 'ready' }]);
		fake.applyAppUpdate.mockRejectedValueOnce(Object.assign(new Error('x'), { code: 'locked' }));
		const watch = new AppUpdateWatch(fake);
		await watch.apply();
		expect(watch.error).toBe('locked');
	});
});

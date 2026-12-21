import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { NativeBridgeError, type AppUpdateState } from '#lib/native/bridge.ts';
import { AppUpdateWatch } from '#lib/native/app-update.svelte.ts';
import AppUpdateBanner from '../shell/app-update-banner.svelte';
import AppUpdateSettings from './app-update-settings.svelte';

const base: AppUpdateState = {
	support: 'supported',
	currentVersion: '0.2.0',
	automatic: true,
	status: 'idle',
	availableVersion: null,
	progress: null,
	checkedAt: null,
	releaseUrl: 'https://github.com/nor0x/otomo/releases',
	releaseNotes: null
};

/** A bridge whose state the test sets; actions are recorded. */
function fakeBridge(
	initial: Partial<AppUpdateState>,
	apply: () => Promise<void> = () => Promise.resolve()
) {
	let state: AppUpdateState = { ...base, ...initial };
	const calls: string[] = [];
	const bridge = {
		getAppUpdate: () => Promise.resolve({ ...state }),
		checkForAppUpdate() {
			calls.push('check');
			state = { ...state, status: 'downloading', availableVersion: '0.3.0', progress: 10 };
			return Promise.resolve({ ...state });
		},
		setAppUpdateAutomatic(enabled: boolean) {
			calls.push(`automatic ${enabled}`);
			state = { ...state, automatic: enabled };
			return Promise.resolve({ ...state });
		},
		async applyAppUpdate() {
			calls.push('apply');
			await apply();
			state = { ...state, status: 'applying' };
		}
	};
	const set = (next: Partial<AppUpdateState>) => (state = { ...state, ...next });
	return { bridge, calls, set };
}

describe('app update settings', () => {
	it('shows what is new in the update found, rendered and sanitized', async () => {
		const { bridge } = fakeBridge({
			status: 'ready',
			availableVersion: '0.3.0',
			releaseNotes:
				'### Features\n\n- **web:** Release notes in settings (abc1234)\n\n<img src=x onerror="alert(1)">'
		});
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateSettings, { watch });

		const notes = page.getByTestId('release-notes');
		await expect
			.element(notes.getByRole('heading', { name: "What's new in otomo 0.3.0" }))
			.toBeVisible();
		await expect.element(notes.getByRole('heading', { name: 'Features' })).toBeVisible();
		await expect.element(notes.getByText(/Release notes in settings \(abc1234\)/)).toBeVisible();
		expect(notes.element().querySelector('[onerror]')).toBeNull();
	});

	it('shows no notes without them', async () => {
		const { bridge } = fakeBridge({ status: 'ready', availableVersion: '0.3.0' });
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateSettings, { watch });
		await expect.element(page.getByText(/0\.3\.0 is ready/)).toBeVisible();
		await expect.element(page.getByTestId('release-notes')).not.toBeInTheDocument();
	});

	it('shows nothing outside the desktop apps', async () => {
		const { bridge } = fakeBridge({ support: 'unavailable' });
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateSettings, { watch });
		await watch.refresh();
		await expect.element(page.getByTestId('app-update-settings')).not.toBeInTheDocument();
	});

	it('checks, shows the download and then offers the restart', async () => {
		const { bridge, calls, set } = fakeBridge({
			status: 'upToDate',
			checkedAt: '2026-12-18T09:00:00Z'
		});
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateSettings, { watch });

		await expect.element(page.getByText('otomo 0.2.0')).toBeVisible();
		await expect.element(page.getByText('otomo is up to date.')).toBeVisible();
		await expect.element(page.getByText(/Last checked/)).toBeVisible();
		await page.getByRole('button', { name: 'Check for updates' }).click();

		await expect.element(page.getByText('Downloading otomo 0.3.0… 10%')).toBeVisible();
		await expect.element(page.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '10');
		await expect.element(page.getByRole('button', { name: 'Check for updates' })).toBeDisabled();
		expect(calls).toEqual(['check']);

		set({ status: 'ready', progress: null });
		await watch.refresh();
		await expect
			.element(page.getByText('otomo 0.3.0 is ready to install. The app restarts to finish.'))
			.toBeVisible();
		await page.getByRole('button', { name: 'Restart to update' }).click();

		expect(calls).toEqual(['check', 'apply']);
		await expect.element(page.getByText('Restarting to install the update…')).toBeVisible();
		await expect.element(page.getByRole('button', { name: 'Restart to update' })).toBeDisabled();
	});

	it('turns automatic updates off', async () => {
		const { bridge, calls } = fakeBridge({});
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateSettings, { watch });

		const box = page.getByRole('checkbox', {
			name: 'Check for and download updates automatically'
		});
		await expect.element(box).toBeChecked();
		await box.click();

		await expect.element(box).not.toBeChecked();
		expect(calls).toEqual(['automatic false']);
	});

	it('says when the restart could not start, and that a locked app must be unlocked', async () => {
		const { bridge } = fakeBridge({ status: 'ready', availableVersion: '0.3.0' }, () =>
			Promise.reject(new NativeBridgeError('locked', 'The app is locked.'))
		);
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateSettings, { watch });

		await page.getByRole('button', { name: 'Restart to update' }).click();
		await expect.element(page.getByText('Unlock otomo first.')).toBeVisible();
	});

	it.each([
		['notInstalled', /cannot update itself/],
		['managedElsewhere', /Windows updates this installed package/],
		['disabled', /updates turned off/]
	] as const)('explains %s and links the releases', async (support, text) => {
		const { bridge } = fakeBridge({ support });
		const opened: string[] = [];
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateSettings, {
			watch,
			openExternal: (url: string) => {
				opened.push(url);
				return Promise.resolve();
			}
		});

		await expect.element(page.getByText(text)).toBeVisible();
		await expect
			.element(page.getByRole('button', { name: 'Check for updates' }))
			.not.toBeInTheDocument();
		await page.getByRole('button', { name: 'Download the new version' }).click();
		expect(opened).toEqual(['https://github.com/nor0x/otomo/releases']);
	});
});

describe('app update banner', () => {
	it('appears when an update is ready, restarts on click, and Later hides it', async () => {
		const { bridge, calls } = fakeBridge({ status: 'ready', availableVersion: '0.3.0' });
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateBanner, { watch });

		await expect.element(page.getByText('otomo 0.3.0 is ready to install.')).toBeVisible();
		await page.getByRole('button', { name: 'Later' }).click();
		await expect.element(page.getByTestId('app-update-banner')).not.toBeInTheDocument();

		watch.dismissed = false;
		await page.getByRole('button', { name: 'Restart to update' }).click();
		expect(calls).toEqual(['apply']);
	});

	it('stays hidden while nothing is ready', async () => {
		const { bridge } = fakeBridge({
			status: 'downloading',
			availableVersion: '0.3.0',
			progress: 5
		});
		const watch = new AppUpdateWatch(bridge);
		await render(AppUpdateBanner, { watch });
		await watch.refresh();
		await expect.element(page.getByTestId('app-update-banner')).not.toBeInTheDocument();
	});
});

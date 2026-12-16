import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import {
	NativeBridgeError,
	type AppLockSetting,
	type DesktopSettingsState
} from '#lib/native/bridge.ts';
import DeviceSettings from './device-settings.svelte';

const mobileDesktopSettings: DesktopSettingsState = {
	available: false,
	keepServerRunning: false,
	allowOtherDevices: false,
	port: 5280,
	publicBaseUrl: null,
	sharing: 'stopped',
	addresses: []
};

/** A bridge with the app lock; `answer` decides how setAppLock ends. */
function fakeBridge(
	initial: AppLockSetting,
	answer: () => Promise<void> = () => Promise.resolve()
) {
	let setting = { ...initial };
	const calls: boolean[] = [];
	const bridge = {
		getAppLock: () => Promise.resolve({ ...setting }),
		getDesktopSettings: () => Promise.resolve(mobileDesktopSettings),
		setDesktopSettings: () => Promise.reject(new NativeBridgeError('unsupported', 'mobile')),
		async setAppLock(enabled: boolean) {
			calls.push(enabled);
			await answer();
			setting = { ...setting, enabled };
		}
	};
	return { bridge, calls };
}

describe('device settings', () => {
	it('turns the app lock on through the bridge', async () => {
		const { bridge, calls } = fakeBridge({ available: true, enabled: false });
		await render(DeviceSettings, { bridge });

		const toggle = page.getByRole('checkbox', { name: 'Require device unlock to open otomo' });
		await expect.element(toggle).not.toBeChecked();
		await expect.element(page.getByText(/After 5 minutes in the background/)).toBeVisible();
		await toggle.click();

		await expect.element(toggle).toBeChecked();
		expect(calls).toEqual([true]);
	});

	it('keeps the setting and says why when the device unlock was not confirmed', async () => {
		const { bridge } = fakeBridge({ available: true, enabled: true }, () =>
			Promise.reject(new NativeBridgeError('cancelled', 'The device credential was not confirmed.'))
		);
		await render(DeviceSettings, { bridge });

		const toggle = page.getByRole('checkbox', { name: 'Require device unlock to open otomo' });
		await expect.element(toggle).toBeChecked();
		await toggle.click();

		await expect
			.element(page.getByRole('status'))
			.toHaveTextContent('Not changed: the device unlock was not confirmed.');
		await expect.element(toggle).toBeChecked();
	});

	it('offers nothing where the device cannot lock the app', async () => {
		const { bridge } = fakeBridge({ available: false, enabled: false });
		await render(DeviceSettings, { bridge });

		await expect
			.element(page.getByRole('checkbox', { name: 'Require device unlock to open otomo' }))
			.toBeDisabled();
		await expect.element(page.getByText(/Not available here/)).toBeVisible();
	});
});

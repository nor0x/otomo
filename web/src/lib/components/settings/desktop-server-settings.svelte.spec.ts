import { describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import {
	NativeBridgeError,
	type DesktopSettings,
	type DesktopSettingsState
} from '#lib/native/bridge.ts';
import { takeRememberedRoute } from '#lib/native/return-route.ts';
import DesktopServerSettings from './desktop-server-settings.svelte';

const lan = { kind: 'lan' as const, address: '192.168.1.10', interfaceName: 'wlan0' };
const tailscale = {
	kind: 'tailscale' as const,
	address: '100.100.77.1',
	interfaceName: 'tailscale0'
};

function desktop(overrides: Partial<DesktopSettingsState> = {}): DesktopSettingsState {
	return {
		available: true,
		keepServerRunning: false,
		allowOtherDevices: false,
		port: 5280,
		publicBaseUrl: null,
		sharing: 'off',
		addresses: [lan, tailscale],
		...overrides
	};
}

/** A desktop whose native side takes the settings it is given; `refuse` makes setDesktopSettings reject. */
function fakeBridge(initial: DesktopSettingsState, refuse?: NativeBridgeError) {
	let state = initial;
	const calls: DesktopSettings[] = [];
	const bridge = {
		getDesktopSettings: () => Promise.resolve(state),
		async setDesktopSettings(settings: DesktopSettings) {
			calls.push(settings);
			await Promise.resolve();
			if (refuse) throw refuse;
			state = {
				...state,
				...settings,
				sharing: settings.allowOtherDevices ? ('on' as const) : ('off' as const)
			};
			return state;
		}
	};
	return { bridge, calls };
}

const me = (hasPassword: boolean) => () =>
	Promise.resolve({
		userId: 'u',
		displayName: 'Owner',
		email: null,
		workspaceId: 'w',
		authKind: 'embedded',
		hasPassword
	});

describe('desktop server settings', () => {
	it('shows nothing outside the desktop apps', async () => {
		const { bridge } = fakeBridge(desktop({ available: false }));
		await render(DesktopServerSettings, { bridge, me: me(true) });
		await expect.element(page.getByText("This computer's server")).not.toBeInTheDocument();
	});

	it('turns keep running on', async () => {
		const { bridge, calls } = fakeBridge(desktop());
		await render(DesktopServerSettings, { bridge, me: me(true) });

		await page
			.getByRole('checkbox', { name: 'Keep the server running when the app is closed' })
			.click();
		await expect.element(page.getByText("Saving restarts this computer's server.")).toBeVisible();
		await page.getByRole('button', { name: 'Save' }).click();

		await expect.element(page.getByTestId('desktop-message')).toHaveTextContent('Saved.');
		expect(calls).toEqual([
			{ keepServerRunning: true, allowOtherDevices: false, port: 5280, publicBaseUrl: null }
		]);
	});

	it('lets other devices connect on the first LAN address and offers pairing', async () => {
		const { bridge, calls } = fakeBridge(desktop());
		await render(DesktopServerSettings, { bridge, me: me(true) });

		await page.getByRole('checkbox', { name: 'Allow other devices to connect' }).click();
		await expect
			.element(page.getByRole('radio', { name: '192.168.1.10 (wlan0, local network)' }))
			.toBeChecked();
		await expect
			.element(page.getByRole('radio', { name: '100.100.77.1 (tailscale0, Tailscale)' }))
			.not.toBeChecked();
		await page.getByRole('button', { name: 'Save' }).click();

		await expect
			.element(page.getByText('Other devices can connect at http://192.168.1.10:5280.'))
			.toBeVisible();
		await expect.element(page.getByRole('button', { name: 'Pair a device' })).toBeVisible();
		expect(calls).toEqual([
			{
				keepServerRunning: false,
				allowOtherDevices: true,
				port: 5280,
				publicBaseUrl: 'http://192.168.1.10:5280'
			}
		]);
	});

	it('remembers this page across the reload that follows when the server moves to its fixed port', async () => {
		sessionStorage.clear();
		const { bridge } = fakeBridge(desktop());
		await render(DesktopServerSettings, {
			bridge,
			me: me(true),
			connectionUrl: () => 'http://127.0.0.1:41234'
		});
		await page.getByRole('checkbox', { name: 'Allow other devices to connect' }).click();
		await page.getByRole('button', { name: 'Save' }).click();
		await expect.element(page.getByTestId('desktop-message')).toHaveTextContent('Saved.');
		expect(takeRememberedRoute()).toBe(location.pathname);
	});

	it('forgets the page when the server keeps its URL', async () => {
		sessionStorage.clear();
		const { bridge } = fakeBridge(desktop());
		await render(DesktopServerSettings, {
			bridge,
			me: me(true),
			connectionUrl: () => 'http://127.0.0.1:5280'
		});
		await page
			.getByRole('checkbox', { name: 'Keep the server running when the app is closed' })
			.click();
		await page.getByRole('button', { name: 'Save' }).click();
		await expect.element(page.getByTestId('desktop-message')).toHaveTextContent('Saved.');
		expect(takeRememberedRoute()).toBeNull();
	});

	it('takes another port, the Tailscale address or an https address', async () => {
		const { bridge, calls } = fakeBridge(desktop());
		await render(DesktopServerSettings, { bridge, me: me(true) });
		await page.getByRole('checkbox', { name: 'Allow other devices to connect' }).click();

		const port = page.getByTestId('desktop-port');
		await port.fill('80');
		await expect.element(page.getByText('Use a port from 1024 to 65535.')).toBeVisible();
		await expect.element(page.getByRole('button', { name: 'Save' })).toBeDisabled();
		await port.fill('5299');
		await page.getByRole('radio', { name: '100.100.77.1 (tailscale0, Tailscale)' }).click();
		await page.getByRole('button', { name: 'Save' }).click();
		await expect.element(page.getByTestId('desktop-message')).toHaveTextContent('Saved.');

		await page.getByRole('radio', { name: 'Another address' }).click();
		await page.getByTestId('desktop-address-other').fill('http://desk.local:5299');
		await expect.element(page.getByText('Enter an https:// address.')).toBeVisible();
		await page.getByTestId('desktop-address-other').fill('https://desk.tailnet.ts.net/');
		await page.getByRole('button', { name: 'Save' }).click();
		await expect
			.element(page.getByText('Other devices can connect at https://desk.tailnet.ts.net.'))
			.toBeVisible();

		expect(calls.map((c) => [c.port, c.publicBaseUrl])).toEqual([
			[5299, 'http://100.100.77.1:5299'],
			[5299, 'https://desk.tailnet.ts.net']
		]);
	});

	it('asks for a password before other devices may connect', async () => {
		const { bridge, calls } = fakeBridge(desktop());
		const setPassword = vi.fn(() => Promise.resolve());
		await render(DesktopServerSettings, { bridge, me: me(false), setPassword });

		await page.getByRole('checkbox', { name: 'Allow other devices to connect' }).click();
		await expect.element(page.getByText(/Set a password for your account first/)).toBeVisible();
		await expect.element(page.getByRole('button', { name: 'Save' })).toBeDisabled();

		await page.getByLabelText('New password').fill('a long password');
		await page.getByLabelText('Repeat the password').fill('another one');
		await page.getByRole('button', { name: 'Set password' }).click();
		await expect.element(page.getByRole('alert')).toHaveTextContent('The passwords do not match.');

		await page.getByLabelText('Repeat the password').fill('a long password');
		await page.getByRole('button', { name: 'Set password' }).click();
		await expect.element(page.getByText('The password is set.')).toBeVisible();
		expect(setPassword).toHaveBeenCalledWith('a long password');

		await page.getByRole('button', { name: 'Save' }).click();
		await expect.element(page.getByTestId('desktop-message')).toHaveTextContent('Saved.');
		expect(calls).toHaveLength(1);
	});

	it('says why the native side refused', async () => {
		const { bridge } = fakeBridge(
			desktop(),
			new NativeBridgeError('not_connected', 'Not the active server.')
		);
		await render(DesktopServerSettings, { bridge, me: me(true) });

		await page.getByRole('checkbox', { name: 'Allow other devices to connect' }).click();
		await page.getByRole('button', { name: 'Save' }).click();

		await expect
			.element(page.getByTestId('desktop-message'))
			.toHaveTextContent(
				'Not saved: switch to This computer first. These settings belong to its server.',
				{
					normalizeWhitespace: true
				}
			);
		await expect
			.element(page.getByRole('checkbox', { name: 'Allow other devices to connect' }))
			.toBeChecked();
	});

	it('reports a taken port and an address the computer no longer has', async () => {
		const { bridge } = fakeBridge(
			desktop({
				allowOtherDevices: true,
				publicBaseUrl: 'http://192.168.7.7:5280',
				sharing: 'portInUse'
			})
		);
		await render(DesktopServerSettings, { bridge, me: me(true) });

		await expect.element(page.getByText(/Port 5280 is used by another program/)).toBeVisible();
		await expect
			.element(page.getByTestId('desktop-address-gone'))
			.toHaveTextContent(
				'http://192.168.7.7:5280 is not an address of this computer anymore. Choose another one.'
			);
		await expect
			.element(page.getByRole('button', { name: 'Pair a device' }))
			.not.toBeInTheDocument();
	});

	it('shows a pairing code with its QR code, link and server address', async () => {
		const { bridge } = fakeBridge(
			desktop({ allowOtherDevices: true, publicBaseUrl: 'http://192.168.1.10:5280', sharing: 'on' })
		);
		const link = `otomo://pair?url=${btoa('http://192.168.1.10:5280').replace(/=+$/, '')}&code=K7QP-M3XD`;
		const pair = vi.fn(() =>
			Promise.resolve({
				code: 'K7QP-M3XD',
				expiresAt: new Date(Date.now() + 5 * 60_000).toISOString(),
				qrPayload: link
			})
		);
		await render(DesktopServerSettings, { bridge, me: me(true), pair });

		await page.getByRole('button', { name: 'Pair a device' }).click();

		await expect.element(page.getByTestId('pair-code')).toHaveTextContent('K7QP-M3XD');
		await expect
			.element(page.getByTestId('pair-server'))
			.toHaveTextContent('http://192.168.1.10:5280');
		await expect.element(page.getByTestId('pair-link')).toHaveTextContent(link);
		await expect
			.element(page.getByRole('img', { name: 'QR code with the pairing link' }))
			.toBeVisible();
		await expect.element(page.getByTestId('pair-expires')).toBeVisible();
		expect(page.getByTestId('pair-expires').element().textContent).toMatch(/expires in [45]:\d\d/);
		await expect.element(page.getByText(/warn that the connection is not encrypted/)).toBeVisible();
		expect(pair).toHaveBeenCalledOnce();
	});
});

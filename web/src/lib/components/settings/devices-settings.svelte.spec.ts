import { describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { Device, DevicePage, Pairing } from '#lib/api/devices.ts';
import { ApiError } from '#lib/api/errors.ts';
import type { DesktopSettingsState } from '#lib/native/bridge.ts';
import QueryHost from '#lib/testing/query-host.svelte';
import { decodeQr, readSvgModules } from '#lib/testing/qr-decode.ts';
import DevicesSettings from './devices-settings.svelte';

// Settings → Devices & pairing (spec 03 API-13, D56).

const b64 = (text: string) => btoa(text).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');

function device(id: string, name: string, extra: Partial<Device> = {}): Device {
	return {
		id,
		name,
		platform: 'Android',
		createdAt: '2026-12-01T10:00:00Z',
		lastSeenAt: new Date(Date.now() - 5 * 60_000).toISOString(),
		revokedAt: null,
		isCurrent: false,
		...extra
	};
}

/** A server with devices; revoking moves one to the revoked list. */
function fakeServer(devices: Device[]) {
	let all = devices;
	const revoked: string[] = [];
	return {
		revoked,
		list: (wantRevoked: boolean): Promise<DevicePage> =>
			Promise.resolve({
				items: all.filter((d) => (d.revokedAt !== null) === wantRevoked),
				nextCursor: null
			}),
		revoke: (id: string) => {
			revoked.push(id);
			all = all.map((d) => (d.id === id ? { ...d, revokedAt: '2026-12-16T12:00:00Z' } : d));
			return Promise.resolve();
		}
	};
}

const browser = {
	getDesktopSettings: () =>
		Promise.resolve({ available: false } as unknown as DesktopSettingsState),
	getConnection: () => Promise.resolve({ baseUrl: '', token: null, profileId: null })
};

function pairing(url: string): Pairing {
	return {
		code: 'K7QP-M3XD',
		expiresAt: new Date(Date.now() + 5 * 60_000).toISOString(),
		qrPayload: `otomo://pair?url=${b64(url)}&code=K7QP-M3XD`
	};
}

async function show(props: Record<string, unknown>) {
	return render(QueryHost, {
		props: { component: DevicesSettings as never, props: { bridge: browser, ...props } }
	});
}

describe('devices settings', () => {
	it('lists active devices and keeps revoked ones in a collapsed list', async () => {
		const server = fakeServer([
			device('a', 'Pixel 9'),
			device('b', 'Old laptop', {
				platform: 'Linux',
				revokedAt: '2026-12-10T08:00:00Z'
			})
		]);
		await show({ list: server.list, revoke: server.revoke });

		const active = page.getByRole('list', { name: 'Paired devices' });
		await expect.element(active.getByText('Pixel 9')).toBeVisible();
		await expect.element(active.getByText(/last seen/)).toBeVisible();
		await expect.element(page.getByText('Old laptop')).not.toBeInTheDocument();

		const toggle = page.getByRole('button', { name: 'Show revoked devices' });
		await expect.element(toggle).toHaveAttribute('aria-expanded', 'false');
		await toggle.click();
		await expect
			.element(page.getByRole('list', { name: 'Revoked devices' }).getByText('Old laptop'))
			.toBeVisible();
		await expect
			.element(page.getByRole('button', { name: 'Hide revoked devices' }))
			.toHaveAttribute('aria-expanded', 'true');
		// A revoked device cannot be revoked again.
		await expect
			.element(page.getByRole('button', { name: 'Revoke Old laptop' }))
			.not.toBeInTheDocument();
	});

	it('revokes a device after confirmation', async () => {
		const server = fakeServer([device('a', 'Pixel 9'), device('c', 'Tablet')]);
		await show({ list: server.list, revoke: server.revoke });

		await page.getByRole('button', { name: 'Revoke Tablet' }).click();
		const dialog = page.getByTestId('device-revoke-dialog');
		await expect.element(dialog.getByText('Revoke Tablet?')).toBeVisible();
		await expect.element(page.getByTestId('device-revoke-current')).not.toBeInTheDocument();
		await dialog.getByRole('button', { name: 'Cancel' }).click();
		expect(server.revoked).toEqual([]);

		await page.getByRole('button', { name: 'Revoke Tablet' }).click();
		await page.getByTestId('device-revoke-confirm').click();
		await vi.waitFor(() => expect(server.revoked).toEqual(['c']));
		await expect
			.element(page.getByRole('list', { name: 'Paired devices' }).getByText('Tablet'))
			.not.toBeInTheDocument();
	});

	it('warns that revoking this device signs this app out', async () => {
		const server = fakeServer([device('me', 'My phone', { isCurrent: true })]);
		await show({ list: server.list, revoke: server.revoke });

		await expect.element(page.getByText('This device', { exact: true })).toBeVisible();
		await page.getByRole('button', { name: 'Revoke My phone' }).click();
		await expect.element(page.getByTestId('device-revoke-current')).toBeVisible();
		expect(page.getByTestId('device-revoke-current').element().textContent).toMatch(
			/Revoking it signs this app out of this server\./
		);
		await page.getByTestId('device-revoke-confirm').click();
		await vi.waitFor(() => expect(server.revoked).toEqual(['me']));
	});

	it('asks for the password before a pairing code, then shows a code whose QR is the pairing link', async () => {
		const server = fakeServer([]);
		let fresh = false;
		const pair = vi.fn(() =>
			fresh
				? Promise.resolve(pairing('https://otomo.example.com'))
				: Promise.reject(
						new ApiError({
							status: 403,
							errorCode: 'reauthentication_required',
							title: 'Forbidden',
							detail: 'Enter your password again to continue.'
						})
					)
		);
		const confirm = vi.fn((password: string) => {
			fresh = password === 'right password';
			return fresh
				? Promise.resolve('2026-12-16T12:10:00Z')
				: Promise.reject(
						new ApiError({ status: 401, errorCode: 'invalid_credentials', title: 'Unauthorized' })
					);
		});
		await show({ list: server.list, revoke: server.revoke, pair, confirm });

		await expect.element(page.getByTestId('devices-empty')).toBeVisible();
		await page.getByTestId('devices-pair').click();
		const password = page.getByLabelText('Password');
		await expect.element(password).toBeVisible();
		await password.fill('wrong');
		await page.getByTestId('reauth-submit').click();
		await expect.element(page.getByText('The password is wrong.')).toBeVisible();
		await password.fill('right password');
		await page.getByTestId('reauth-submit').click();

		await expect.element(page.getByTestId('pair-code')).toHaveTextContent('K7QP-M3XD');
		expect(pair).toHaveBeenCalledTimes(2);
		await expect.element(page.getByTestId('pair-loopback')).not.toBeInTheDocument();
		const svg = page.getByRole('img', { name: 'QR code with the pairing link' });
		await expect.element(svg).toBeVisible();
		expect(decodeQr(readSvgModules(svg.element() as unknown as SVGSVGElement)).text).toBe(
			pairing('https://otomo.example.com').qrPayload
		);
	});

	it('warns when the pairing link names this computer only', async () => {
		const server = fakeServer([]);
		const pair = () => Promise.resolve(pairing('http://127.0.0.1:5280'));
		await show({ list: server.list, revoke: server.revoke, pair });

		await page.getByTestId('devices-pair').click();
		await expect.element(page.getByTestId('pair-code')).toBeVisible();
		await expect.element(page.getByTestId('pair-loopback')).toBeVisible();
		expect(page.getByTestId('pair-loopback').element().textContent?.trim()).toMatch(
			/^Other devices cannot reach http:\/\/127\.0\.0\.1:5280: it is this computer's own address\./
		);
	});

	it('points a desktop that does not share its server to This device instead of a code', async () => {
		const server = fakeServer([]);
		const pair = vi.fn(() => Promise.resolve(pairing('http://192.168.1.10:5280')));
		const desktop = (sharing: DesktopSettingsState['sharing'], profileId: string) => ({
			getDesktopSettings: () =>
				Promise.resolve({
					available: true,
					keepServerRunning: false,
					allowOtherDevices: sharing === 'on',
					port: 5280,
					publicBaseUrl: null,
					sharing,
					addresses: []
				}),
			getConnection: () =>
				Promise.resolve({ baseUrl: 'http://127.0.0.1:5391', token: 'ote_x', profileId })
		});

		const off = await show({
			list: server.list,
			revoke: server.revoke,
			pair,
			bridge: desktop('off', 'local')
		});
		await expect
			.element(page.getByRole('link', { name: 'Open Settings → This device' }))
			.toHaveAttribute('href', '/settings/device');
		await expect.element(page.getByTestId('devices-pair')).not.toBeInTheDocument();
		await off.unmount();

		// Sharing, or connected to another server: pairing as usual.
		for (const bridge of [desktop('on', 'local'), desktop('off', 'remote-1')]) {
			const screen = await show({ list: server.list, revoke: server.revoke, pair, bridge });
			await expect.element(page.getByTestId('devices-pair')).toBeVisible();
			await expect.element(page.getByTestId('devices-not-sharing')).not.toBeInTheDocument();
			await screen.unmount();
		}
		expect(pair).not.toHaveBeenCalled();
	});
});

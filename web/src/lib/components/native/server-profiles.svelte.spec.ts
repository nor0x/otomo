import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import {
	NativeBridgeError,
	type NativeBridge,
	type Platform,
	type ServerProfile
} from '#lib/native/bridge.ts';
import ServerProfiles from './server-profiles.svelte';

type Call = [string, ...unknown[]];

/** A native bridge that records the profile calls and refuses http to a private address without confirmation. */
function fakeBridge(
	options: { platform?: Platform; profiles?: ServerProfile[]; activeId?: string | null } = {}
) {
	const calls: Call[] = [];
	let profiles = options.profiles ?? [
		{ id: 'local', name: 'This computer', baseUrl: 'http://127.0.0.1:5391', isLocal: true }
	];
	const bridge = {
		platform: options.platform ?? 'linux',
		isNative: true,
		getConnection: () =>
			Promise.resolve({
				baseUrl: 'http://127.0.0.1:5391',
				token: 'ote_x',
				profileId: options.activeId ?? 'local'
			}),
		listProfiles: () => Promise.resolve(profiles),
		addProfileByPairing(url, code, name, opts) {
			calls.push(['addProfileByPairing', url, code, name, opts]);
			if (url.startsWith('http://10.') && !opts?.allowPrivateHttp)
				return Promise.reject(new NativeBridgeError('confirmation_required', 'Confirm http.'));
			if (code === 'BAD0-0000')
				return Promise.reject(
					new NativeBridgeError(
						'pairing_failed',
						'The server refused the pairing: pairing_code_invalid (HTTP 400).'
					)
				);
			return Promise.resolve({ id: 'p1', name, baseUrl: url, isLocal: false });
		},
		switchProfile(id) {
			calls.push(['switchProfile', id]);
			return Promise.resolve();
		},
		removeProfile(id) {
			calls.push(['removeProfile', id]);
			profiles = profiles.filter((p) => p.id !== id);
			return Promise.resolve();
		},
		scanQrCode: () =>
			Promise.resolve('otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxlLmNvbQ&code=K7QP-M3XD')
	} as Partial<NativeBridge> as NativeBridge;
	return { bridge, calls };
}

const remote: ServerProfile = {
	id: 'p1',
	name: 'Office',
	baseUrl: 'https://otomo.example.com',
	isLocal: false
};

describe('server profiles', () => {
	it('lists the profiles with the active one and switches', async () => {
		const { bridge, calls } = fakeBridge({
			profiles: [
				{ id: 'local', name: 'This computer', baseUrl: 'http://127.0.0.1:5391', isLocal: true },
				remote
			],
			activeId: 'p1'
		});
		await render(ServerProfiles, { bridge });

		const list = page.getByTestId('connect-profiles');
		await expect.element(list.getByText('This computer')).toBeVisible();
		await expect.element(list.getByRole('listitem').nth(1).getByText('Active')).toBeVisible();
		await expect
			.element(list.getByRole('listitem').nth(0).getByText('Active'))
			.not.toBeInTheDocument();
		await expect
			.element(page.getByRole('button', { name: 'Remove This computer' }))
			.not.toBeInTheDocument();

		await list.getByRole('button', { name: 'Open' }).first().click();
		expect(calls).toEqual([['switchProfile', 'local']]);
	});

	it('fills the code and name from a pairing link and pairs', async () => {
		const { bridge, calls } = fakeBridge();
		await render(ServerProfiles, { bridge });

		await page
			.getByLabelText('Server address')
			.fill('otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxlLmNvbS8&code=K7QP-M3XD');
		await expect
			.element(page.getByLabelText('Server address'))
			.toHaveValue('https://otomo.example.com');
		await expect.element(page.getByLabelText('Pairing code')).toHaveValue('K7QP-M3XD');
		await expect.element(page.getByLabelText('Name')).toHaveValue('otomo.example.com');
		await expect
			.element(page.getByRole('button', { name: 'Scan QR code' }))
			.not.toBeInTheDocument();

		await page.getByRole('button', { name: 'Pair' }).click();
		await expect
			.poll(() => calls)
			.toEqual([
				[
					'addProfileByPairing',
					'https://otomo.example.com',
					'K7QP-M3XD',
					'otomo.example.com',
					{ allowPrivateHttp: false }
				]
			]);
	});

	it('asks before pairing over http with a private address, and retries with the confirmation', async () => {
		const { bridge, calls } = fakeBridge();
		await render(ServerProfiles, { bridge });

		await page.getByLabelText('Server address').fill('http://10.0.0.5:5280/');
		await page.getByLabelText('Pairing code').fill('K7QP-M3XD');
		await page.getByRole('button', { name: 'Pair' }).click();
		await expect.element(page.getByTestId('connect-http-warning')).toBeVisible();
		expect(calls).toHaveLength(1);

		await page.getByRole('button', { name: 'Connect anyway' }).click();
		await expect.poll(() => calls.length).toBe(2);
		expect(calls[1]).toEqual([
			'addProfileByPairing',
			'http://10.0.0.5:5280',
			'K7QP-M3XD',
			'10.0.0.5',
			{ allowPrivateHttp: true }
		]);
	});

	it('shows a refused pairing as text', async () => {
		const { bridge } = fakeBridge();
		await render(ServerProfiles, { bridge });

		await page.getByLabelText('Server address').fill('https://otomo.example.com');
		await page.getByLabelText('Pairing code').fill('BAD0-0000');
		await page.getByRole('button', { name: 'Pair' }).click();
		await expect
			.element(page.getByRole('alert'))
			.toHaveTextContent(
				'Pairing failed. The server refused the pairing: pairing_code_invalid (HTTP 400).'
			);
	});

	it('after a refused token offers to pair the same server again or remove it', async () => {
		const { bridge, calls } = fakeBridge({
			profiles: [
				{ id: 'local', name: 'This computer', baseUrl: 'http://127.0.0.1:5391', isLocal: true },
				remote
			],
			activeId: 'p1'
		});
		await render(ServerProfiles, { bridge, unauthorized: true });

		await expect
			.element(
				page.getByTestId('connect-unauthorized').getByText('Office no longer accepts this device')
			)
			.toBeVisible();
		await expect.element(page.getByRole('heading', { name: 'Pair again' })).toBeVisible();
		await expect
			.element(page.getByLabelText('Server address'))
			.toHaveValue('https://otomo.example.com');
		await expect.element(page.getByLabelText('Name')).toHaveValue('Office');

		await page.getByTestId('connect-unauthorized').getByRole('button', { name: 'Remove' }).click();
		await page.getByRole('dialog').getByRole('button', { name: 'Remove' }).click();
		await expect.poll(() => calls).toEqual([['removeProfile', 'p1']]);
		await expect.element(page.getByText('Office', { exact: true })).not.toBeInTheDocument();
	});

	it('fills in the form from an opened pairing link and pairs only when the user submits', async () => {
		const { bridge, calls } = fakeBridge({
			profiles: [
				{ id: 'local', name: 'This computer', baseUrl: 'http://127.0.0.1:5391', isLocal: true },
				remote
			],
			activeId: 'p1'
		});
		let used = 0;
		await render(ServerProfiles, {
			bridge,
			unauthorized: true,
			pairLink: 'otomo://pair?url=aHR0cHM6Ly9uZXcuZXhhbXBsZS5jb20&code=NEW0-CODE',
			onpairlinkused: () => used++
		});

		await expect
			.element(page.getByLabelText('Server address'))
			.toHaveValue('https://new.example.com');
		await expect.element(page.getByLabelText('Pairing code')).toHaveValue('NEW0-CODE');
		await expect.element(page.getByLabelText('Name')).toHaveValue('new.example.com');
		expect(used).toBe(1);
		// The unauthorized prefill (the old server) does not overwrite the link, and nothing is paired yet.
		await expect.poll(() => calls).toEqual([]);

		await page.getByRole('button', { name: 'Pair' }).click();
		await expect
			.poll(() => calls)
			.toEqual([
				[
					'addProfileByPairing',
					'https://new.example.com',
					'NEW0-CODE',
					'new.example.com',
					{ allowPrivateHttp: false }
				]
			]);
	});

	it('says so when an opened link is not a pairing link', async () => {
		const { bridge, calls } = fakeBridge();
		await render(ServerProfiles, {
			bridge,
			pairLink: 'otomo://pair?url=amF2YXNjcmlwdDphbGVydCgxKQ&code=K7QP-M3XD'
		});

		await expect.element(page.getByText('This link is not an otomo pairing link.')).toBeVisible();
		await expect.element(page.getByLabelText('Server address')).toHaveValue('');
		expect(calls).toEqual([]);
	});

	it('scans a pairing QR code on mobile', async () => {
		const { bridge } = fakeBridge({ platform: 'android', profiles: [], activeId: null });
		await render(ServerProfiles, { bridge });

		await page.getByRole('button', { name: 'Scan QR code' }).click();
		await expect
			.element(page.getByLabelText('Server address'))
			.toHaveValue('https://otomo.example.com');
		await expect.element(page.getByLabelText('Pairing code')).toHaveValue('K7QP-M3XD');
	});
});

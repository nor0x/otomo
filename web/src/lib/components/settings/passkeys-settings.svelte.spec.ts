import { describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { ApiError } from '#lib/api/errors.ts';
import type { Passkey } from '#lib/api/passkeys.ts';
import type { PasskeyCredentialJson } from '#lib/native/bridge.ts';
import QueryHost from '#lib/testing/query-host.svelte';
import PasskeysSettings from './passkeys-settings.svelte';

// Settings → Sign-in & passkeys (spec 03 API-11, D57).

const reauth = () =>
	new ApiError({ status: 403, errorCode: 'reauthentication_required', title: 'Confirm' });

function passkey(id: string, name: string, extra: Partial<Passkey> = {}): Passkey {
	return { id, name, createdAt: '2026-12-01T10:00:00Z', isBackedUp: false, ...extra };
}

/** A server with passkeys that asks for the password once before adding or removing. */
function fakeServer(passkeys: Passkey[]) {
	let all = passkeys;
	let fresh = false;
	const registered: Array<{ credential: PasskeyCredentialJson; name: string }> = [];
	return {
		registered,
		confirm: vi.fn(() => {
			fresh = true;
			return Promise.resolve({});
		}),
		list: () => Promise.resolve(all),
		creationOptions: vi.fn(() =>
			fresh ? Promise.resolve({ challenge: 'c1' }) : Promise.reject(reauth())
		),
		register: (credential: PasskeyCredentialJson, name: string) => {
			registered.push({ credential, name });
			const added = passkey('new', name || 'Passkey 2026-12-16');
			all = [...all, added];
			return Promise.resolve(added);
		},
		rename: (id: string, name: string) => {
			all = all.map((p) => (p.id === id ? { ...p, name } : p));
			return Promise.resolve(all.find((p) => p.id === id)!);
		},
		remove: (id: string) => {
			if (!fresh) return Promise.reject(reauth());
			all = all.filter((p) => p.id !== id);
			return Promise.resolve();
		}
	};
}

const credential = { id: 'cred', type: 'public-key' } as unknown as PasskeyCredentialJson;

function browser(
	create: () => Promise<PasskeyCredentialJson | null> = () => Promise.resolve(credential)
) {
	return {
		isNative: false,
		passkeysSupported: () => Promise.resolve(true),
		createPasskey: vi.fn(create)
	};
}

async function show(props: Record<string, unknown>) {
	return render(QueryHost, {
		props: { component: PasskeysSettings as never, props: { bridge: browser(), ...props } }
	});
}

describe('passkeys settings', () => {
	it('lists the passkeys with their names and whether they are synced', async () => {
		const server = fakeServer([passkey('a', 'Laptop', { isBackedUp: true }), passkey('b', 'Key')]);
		await show({ ...server });
		const list = page.getByRole('list', { name: 'Passkeys' });
		await expect.element(list.getByText('Laptop')).toBeVisible();
		await expect.element(list.getByText('Synced')).toBeVisible();
		await expect.element(list.getByText('Key')).toBeVisible();
		expect(page.getByText(/^Added /).elements()).toHaveLength(2);
		await expect.element(page.getByTestId('passkeys-add')).toBeVisible();
		await expect.element(page.getByTestId('passkeys-unsupported')).not.toBeInTheDocument();
	});

	it('offers no "Add" where the browser or the app cannot make passkeys', async () => {
		const server = fakeServer([]);
		const unsupported = { ...browser(), passkeysSupported: () => Promise.resolve(false) };
		const first = await show({ ...server, bridge: unsupported });
		await expect.element(page.getByTestId('passkeys-empty')).toBeVisible();
		await expect.element(page.getByText(/need HTTPS \(or localhost\)/)).toBeVisible();
		await expect.element(page.getByTestId('passkeys-add')).not.toBeInTheDocument();
		await first.unmount();

		await show({ ...server, bridge: { ...unsupported, isNative: true } });
		await expect.element(page.getByText(/Add passkeys in a browser/)).toBeVisible();
		await expect.element(page.getByTestId('passkeys-add')).not.toBeInTheDocument();
	});

	it('asks for the password, then adds a passkey with its name', async () => {
		const server = fakeServer([]);
		const bridge = browser();
		await show({ ...server, bridge });

		await page.getByTestId('passkeys-add').click();
		await expect.element(page.getByTestId('reauth-dialog')).toBeVisible();
		await page.getByLabelText('Password').fill('owner password');
		await page.getByTestId('reauth-submit').click();
		expect(server.confirm).toHaveBeenCalledWith('owner password');

		await page.getByLabelText('Name').fill('Work laptop');
		await page.getByTestId('passkey-submit').click();
		await expect
			.element(page.getByRole('list', { name: 'Passkeys' }).getByText('Work laptop'))
			.toBeVisible();
		expect(bridge.createPasskey).toHaveBeenCalledWith({ challenge: 'c1' });
		expect(server.registered).toEqual([{ credential, name: 'Work laptop' }]);
		await expect.element(page.getByTestId('passkey-dialog')).not.toBeInTheDocument();
	});

	it('says so when the user cancels or the device already has a passkey', async () => {
		const server = fakeServer([]);
		await server.confirm();
		const bridge = browser(() => Promise.resolve(null));
		await show({ ...server, bridge });

		await page.getByTestId('passkeys-add').click();
		await page.getByTestId('passkey-submit').click();
		await expect.element(page.getByText('No passkey was made.')).toBeVisible();

		bridge.createPasskey.mockRejectedValueOnce(new DOMException('known', 'InvalidStateError'));
		await page.getByTestId('passkey-submit').click();
		await expect.element(page.getByText(/already has a passkey/)).toBeVisible();
		expect(server.registered).toEqual([]);
	});

	it('renames a passkey, and removes one after the password', async () => {
		const server = fakeServer([passkey('a', 'Laptop'), passkey('b', 'Key')]);
		await show({ ...server });

		await page.getByRole('button', { name: 'Rename Laptop' }).click();
		await page.getByLabelText('Name').fill('Old laptop');
		await page.getByTestId('passkey-submit').click();
		await expect.element(page.getByText('Old laptop')).toBeVisible();

		await page.getByRole('button', { name: 'Remove Key' }).click();
		await expect
			.element(page.getByTestId('passkey-dialog').getByRole('heading', { name: 'Remove Key?' }))
			.toBeVisible();
		await page.getByTestId('passkey-submit').click();
		await page.getByLabelText('Password').fill('owner password');
		await page.getByTestId('reauth-submit').click();
		await expect
			.element(page.getByRole('list', { name: 'Passkeys' }).getByText('Key', { exact: true }))
			.not.toBeInTheDocument();
		await expect.element(page.getByText('Old laptop')).toBeVisible();
	});
});

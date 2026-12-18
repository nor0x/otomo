import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { owner, signIn } from './helpers.ts';

// Spec 03 API-13 (D56): Settings → Devices & pairing. The dialog asks for the password first (a pairing code needs a
// fresh authentication), then shows a code that a new device pairs with over POST /api/devices/pair; the device is
// listed, revoked after confirmation, moves to the revoked list, and its token is refused from then on.

test('pair a device with the dialog, see it listed, revoke it', async ({
	page,
	playwright,
	baseURL
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/settings/devices');
	await expect(page.getByRole('heading', { name: 'Devices & pairing' })).toBeVisible();
	await expect(
		page.getByRole('navigation', { name: 'Settings sections' }).getByRole('link', {
			name: 'Devices & pairing'
		})
	).toHaveAttribute('aria-current', 'page');

	// Signing in is not a fresh authentication: the dialog asks for the password before it shows a code.
	await page.getByTestId('devices-pair').click();
	const dialog = page.getByTestId('pair-device-dialog');
	await expect(dialog.getByTestId('reauth-dialog')).toBeVisible();
	await expectAccessible(page, 'Devices & pairing, password before a code');
	await dialog.getByLabel('Password').fill(owner.password);
	await dialog.getByTestId('reauth-submit').click();

	const code = (await dialog.getByTestId('pair-code').textContent())?.trim() ?? '';
	expect(code).toMatch(/^[A-Z2-9]{4}-[A-Z2-9]{4}$/);
	await expect(dialog.getByRole('img', { name: 'QR code with the pairing link' })).toBeVisible();
	await expect(dialog.getByTestId('pair-link')).toContainText(`&code=${code}`);
	// The e2e server has no public address and listens on loopback: the dialog says other devices cannot reach it.
	await expect(dialog.getByTestId('pair-loopback')).toBeVisible();
	await expectAccessible(page, 'Devices & pairing, pairing dialog open');

	// The new device pairs from outside the browser, without a cookie.
	const phone = await playwright.request.newContext({
		baseURL,
		extraHTTPHeaders: { 'X-Otomo-Client': 'android' }
	});
	try {
		const paired = await phone.post('/api/devices/pair', {
			data: { code, deviceName: 'E2E phone', platform: 'Android' }
		});
		expect(paired.status()).toBe(200);
		const { token } = (await paired.json()) as { token: string };
		const auth = { Authorization: `Bearer ${token}` };
		expect((await phone.get('/api/me', { headers: auth })).status()).toBe(200);

		await dialog.getByRole('button', { name: 'Close' }).click();
		const active = page.getByRole('list', { name: 'Paired devices' });
		const row = active.getByTestId('device-row').filter({ hasText: 'E2E phone' });
		await expect(row).toBeVisible();
		await expect(row).toContainText('Android');

		await row.getByRole('button', { name: 'Revoke E2E phone' }).click();
		const confirm = page.getByTestId('device-revoke-dialog');
		await expect(confirm).toContainText('Revoke E2E phone?');
		await expectAccessible(page, 'Devices & pairing, revoke confirmation');
		await page.getByTestId('device-revoke-confirm').click();
		await expect(confirm).toHaveCount(0);
		await expect(row).toHaveCount(0);

		await page.getByRole('button', { name: 'Show revoked devices' }).click();
		await expect(
			page.getByRole('list', { name: 'Revoked devices' }).getByText('E2E phone')
		).toBeVisible();

		const refused = await phone.get('/api/me', { headers: auth });
		expect(refused.status()).toBe(401);
		expect(((await refused.json()) as { errorCode: string }).errorCode).toBe('unauthenticated');
	} finally {
		await phone.dispose();
	}
});

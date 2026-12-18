import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { owner } from './helpers.ts';

// Spec 03 API-11 (D57): passkeys in Settings → Sign-in & passkeys and on the login page, with Chromium's virtual
// authenticator (CDP WebAuthn domain) standing in for the device. WebAuthn takes no IP address as relying party, so
// the test uses http://localhost (a secure context) instead of the 127.0.0.1 the other files use.

test('add a passkey, sign in with it, remove it', async ({ page, baseURL }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	const origin = new URL(baseURL!);
	origin.hostname = 'localhost';
	const at = (path: string) => new URL(path, origin).toString();
	const headers = { 'X-Otomo-Client': 'web' };

	// On an IP address the login page offers no passkey.
	await page.goto('/login');
	await expect(page.getByRole('button', { name: 'Sign in', exact: true })).toBeVisible();
	await expect(page.getByTestId('login-passkey')).toHaveCount(0);

	const cdp = await page.context().newCDPSession(page);
	await cdp.send('WebAuthn.enable');
	const { authenticatorId } = await cdp.send('WebAuthn.addVirtualAuthenticator', {
		options: {
			protocol: 'ctap2',
			transport: 'internal',
			hasResidentKey: true,
			hasUserVerification: true,
			isUserVerified: true,
			automaticPresenceSimulation: true
		}
	});

	await page.goto(at('/login?next=%2Fsettings%2Fsign-in'));
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password').fill(owner.password);
	await page.getByRole('button', { name: 'Sign in', exact: true }).click();
	await expect(page).toHaveURL(/\/settings\/sign-in$/);
	await expect(page.getByRole('heading', { name: 'Sign-in & passkeys' })).toBeVisible();
	await expect(page.getByTestId('passkeys-empty')).toBeVisible();
	await expectAccessible(page, 'Sign-in & passkeys');

	// Signing in is not a fresh authentication: adding asks for the password, then for a name.
	await page.getByTestId('passkeys-add').click();
	await expect(page.getByTestId('reauth-dialog')).toBeVisible();
	await page.getByLabel('Password').fill(owner.password);
	await page.getByTestId('reauth-submit').click();
	await expect(page.getByTestId('passkey-dialog')).toBeVisible();
	await expectAccessible(page, 'Sign-in & passkeys, add dialog open');
	await page.getByLabel('Name').fill('E2E laptop');
	await page.getByTestId('passkey-submit').click();
	const list = page.getByRole('list', { name: 'Passkeys' });
	await expect(list.getByText('E2E laptop')).toBeVisible();
	const { credentials } = await cdp.send('WebAuthn.getCredentials', { authenticatorId });
	expect(credentials).toHaveLength(1);
	expect(credentials[0].isResidentCredential).toBe(true);

	// A new session signs in with the passkey alone; it is a normal sign-in, not a fresh authentication.
	await page.context().clearCookies();
	await page.goto(at('/login?next=%2Fsettings%2Fsign-in'));
	await page.getByTestId('login-passkey').click();
	await expect(page).toHaveURL(/\/settings\/sign-in$/);
	const me = await page.request.get(at('/api/me'), { headers });
	expect(me.ok()).toBe(true);
	expect(((await me.json()) as { authKind: string }).authKind).toBe('cookie');
	const pairing = await page.request.post(at('/api/devices/pairing'), { headers });
	expect(pairing.status()).toBe(403);
	expect(((await pairing.json()) as { errorCode: string }).errorCode).toBe(
		'reauthentication_required'
	);

	// Removing asks for the password; the passkey then signs in no more.
	await page.getByRole('button', { name: 'Remove E2E laptop' }).click();
	await page.getByTestId('passkey-submit').click();
	await page.getByLabel('Password').fill(owner.password);
	await page.getByTestId('reauth-submit').click();
	await expect(page.getByTestId('passkeys-empty')).toBeVisible();

	await page.context().clearCookies();
	await page.goto(at('/login'));
	await page.getByTestId('login-passkey').click();
	await expect(page.getByRole('alert')).toBeVisible();
	await expect(page).toHaveURL(/\/login$/);

	await cdp.send('WebAuthn.removeVirtualAuthenticator', { authenticatorId });
});

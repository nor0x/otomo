import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { signIn } from './helpers.ts';

// Spec 26 HD-10: export a design of the local pack as a pack, import the zip after its preview, and uninstall it.

const headers = { 'X-Otomo-Client': 'web' };

test('home sharing: export the local pack, preview and install the zip, uninstall it', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1300, height: 1000 });
	await signIn(page, '/');
	const cloned = await page.request.post('/api/home/designs/clone', {
		headers,
		data: { ref: 'otomo/otomo#room', newName: null }
	});
	expect(cloned.ok(), await cloned.text()).toBe(true);
	const design = ((await cloned.json()) as { ref: string }).ref.split('#')[1];
	await page.goto('/settings/home');

	await page.getByTestId('home-settings-tab-packs').click();
	const local = page.locator('[data-key="local/local"]');
	await local.getByTestId('home-pack-export-button').click();
	const dialog = page.getByTestId('home-pack-export');
	await dialog.getByLabel('Title').fill('Shared room');
	await expect(dialog.getByLabel('Pack name')).toHaveValue('shared-room');
	await dialog.getByLabel('Author ID').fill('e2e');
	// Earlier tests may have added designs to the local pack: export only the copy made here.
	await dialog.locator(`input[type="checkbox"][value="${design}"]`).check();
	await expectAccessible(page, 'home pack export');
	const downloaded = page.waitForEvent('download');
	await dialog.getByTestId('home-pack-export-download').click();
	const download = await downloaded;
	expect(download.suggestedFilename()).toBe('e2e-shared-room-1.0.0.otomo-pack.zip');
	const path = info.outputPath(download.suggestedFilename());
	await download.saveAs(path);
	await expect(dialog).toHaveCount(0);

	// Import: the preview comes first and installs nothing.
	await page.getByTestId('home-pack-file').setInputFiles(path);
	const preview = page.getByTestId('pack-import-preview');
	await expect(preview).toContainText('Shared room');
	await expect(preview).toContainText('e2e/shared-room');
	await expect(page.getByTestId('pack-import-status')).toContainText('New pack');
	await expect(page.locator('[data-key="e2e/shared-room"]')).toHaveCount(0);
	await page.screenshot({ path: info.outputPath('import-preview.png') });
	await page.getByTestId('pack-import-install').click();
	const installed = page.locator('[data-key="e2e/shared-room"]');
	await expect(installed).toContainText('Installed');
	await expect(preview).toHaveCount(0);

	// Its design is offered like any other.
	await page.getByTestId('home-settings-tab-designs').click();
	await expect(page.locator(`[data-ref="e2e/shared-room#${design}"]`)).toBeVisible();

	// The same zip again would replace it.
	await page.getByTestId('home-settings-tab-packs').click();
	await page.getByTestId('home-pack-file').setInputFiles(path);
	await expect(page.getByTestId('pack-import-status')).toContainText('Replaces version 1.0.0');
	await preview.getByRole('button', { name: 'Cancel' }).click();

	await installed.getByTestId('home-pack-uninstall').click();
	await installed.getByTestId('home-pack-uninstall-yes').click();
	await expect(installed).toHaveCount(0);
});

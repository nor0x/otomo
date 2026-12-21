import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { ServerUpdate } from '#lib/api/server-update.ts';
import IncompatibleScreen from './incompatible-screen.svelte';
import NewBuildBanner from './new-build-banner.svelte';
import ServerUpdateBanner from './server-update-banner.svelte';

// The shell's new-build and server update banners, and /incompatible (spec 25 §6.2-§6.4).

const available: ServerUpdate = {
	status: 'available',
	currentVersion: '0.1.0',
	latestVersion: '0.2.0',
	releaseUrl: 'https://github.com/nor0x/otomo/releases/tag/v0.2.0',
	publishedAt: null,
	checkedAt: null,
	deployment: 'binary',
	releaseNotes: null
};

describe('new build banner', () => {
	it('offers a reload once SvelteKit sees a new build, in the browser only', async () => {
		let reloads = 0;
		const old = await render(NewBuildBanner, {
			version: { current: false },
			native: false,
			onreload: () => reloads++
		});
		await expect.element(page.getByTestId('new-build-banner')).not.toBeInTheDocument();
		await old.unmount();

		const native = await render(NewBuildBanner, { version: { current: true }, native: true });
		await expect.element(page.getByTestId('new-build-banner')).not.toBeInTheDocument();
		await native.unmount();

		await render(NewBuildBanner, {
			version: { current: true },
			native: false,
			onreload: () => reloads++
		});
		await expect
			.element(page.getByTestId('new-build-banner'))
			.toMatchTextContent(/updated on the server/);
		await page.getByTestId('new-build-reload').click();
		expect(reloads).toBe(1);
	});
});

describe('server update banner', () => {
	it('links the way to update and puts the version off with Later', async () => {
		const dismissed: string[] = [];
		const opened: string[] = [];
		await render(ServerUpdateBanner, {
			state: available,
			dismissed: null,
			ondismiss: (v: string) => dismissed.push(v),
			openExternal: (url: string) => opened.push(url)
		});
		const banner = page.getByTestId('server-update-banner');
		await expect.element(banner).toMatchTextContent(/otomo 0\.2\.0 is available for this server\./);
		await expect
			.element(page.getByTestId('server-update-banner-how'))
			.toHaveAttribute('href', '/settings/about');
		await page.getByRole('button', { name: "What's new" }).click();
		await page.getByTestId('server-update-banner-later').click();
		expect(opened).toEqual([available.releaseUrl]);
		expect(dismissed).toEqual(['0.2.0']);
	});

	it('stays hidden for a version put off', async () => {
		await render(ServerUpdateBanner, {
			state: available,
			dismissed: '0.2.0',
			ondismiss: () => {},
			openExternal: () => {}
		});
		await expect.element(page.getByTestId('server-update-banner')).not.toBeInTheDocument();
	});
});

describe('incompatible screen', () => {
	const common = {
		host: 'otomo.example.com',
		serverVersion: '2.0.0',
		apiVersion: 2,
		minClientApiVersion: 2,
		onreload: () => {},
		onswitch: () => {}
	};

	it('tells a browser tab to reload', async () => {
		let reloads = 0;
		await render(IncompatibleScreen, {
			...common,
			compat: 'appTooOld',
			platform: 'web',
			onreload: () => reloads++
		});
		await expect.element(page.getByTestId('incompatible-body')).toMatchTextContent(/Reload/);
		await expect.element(page.getByTestId('incompatible-versions')).toMatchTextContent(/API 2/);
		await expect.element(page.getByTestId('incompatible-switch')).not.toBeInTheDocument();
		await page.getByTestId('incompatible-reload').click();
		expect(reloads).toBe(1);
	});

	it('lets an app whose server is too old switch servers', async () => {
		let switches = 0;
		await render(IncompatibleScreen, {
			...common,
			apiVersion: 0,
			compat: 'serverTooOld',
			platform: 'android',
			onswitch: () => switches++
		});
		await expect
			.element(page.getByTestId('incompatible-body'))
			.toMatchTextContent(/otomo\.example\.com runs an older otomo/);
		await expect.element(page.getByTestId('incompatible-reload')).not.toBeInTheDocument();
		await page.getByTestId('incompatible-switch').click();
		expect(switches).toBe(1);
	});
});

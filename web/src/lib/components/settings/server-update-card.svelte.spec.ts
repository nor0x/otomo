import { describe, expect, it } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { ServerUpdate } from '#lib/api/server-update.ts';
import ServerUpdateCard from './server-update-card.svelte';

// Settings → About → Server updates (spec 25 §6.2).

const base: ServerUpdate = {
	status: 'upToDate',
	currentVersion: '0.1.0',
	latestVersion: '0.1.0',
	releaseUrl: 'https://github.com/nor0x/otomo/releases/tag/v0.1.0',
	publishedAt: null,
	checkedAt: '2026-12-18T12:00:00Z',
	deployment: 'container',
	releaseNotes: null
};

function props(state: Partial<ServerUpdate>) {
	const calls: string[] = [];
	return {
		calls,
		props: {
			state: { ...base, ...state },
			oncheck: () => calls.push('check'),
			openExternal: (url: string) => calls.push(`open ${url}`)
		}
	};
}

describe('server update card', () => {
	it('shows what is new in the available release', async () => {
		const { props: p } = props({
			status: 'available',
			latestVersion: '0.2.0',
			releaseNotes: '### Fixes\n\n- A fix for the scheduler (abc1234)'
		});
		await render(ServerUpdateCard, p);
		const notes = page.getByTestId('release-notes');
		await expect
			.element(notes.getByRole('heading', { name: "What's new in otomo 0.2.0" }))
			.toBeVisible();
		await expect.element(notes.getByText('A fix for the scheduler (abc1234)')).toBeVisible();
	});

	it('shows no notes while up to date', async () => {
		const { props: p } = props({ releaseNotes: '- Already running this' });
		await render(ServerUpdateCard, p);
		await expect.element(page.getByTestId('server-update-status')).toBeVisible();
		await expect.element(page.getByTestId('release-notes')).not.toBeInTheDocument();
	});

	it('says the server is up to date and checks on request', async () => {
		const { calls, props: p } = props({});
		await render(ServerUpdateCard, p);
		await expect
			.element(page.getByTestId('server-update-status'))
			.toMatchTextContent(/0\.1\.0, the latest/);
		await expect.element(page.getByTestId('server-update-how')).not.toBeInTheDocument();
		await page.getByTestId('server-update-check').click();
		expect(calls).toEqual(['check']);
	});

	it('shows the compose commands for a container, with the backup first', async () => {
		const { calls, props: p } = props({
			status: 'available',
			latestVersion: '0.2.0',
			releaseUrl: 'https://github.com/nor0x/otomo/releases/tag/v0.2.0'
		});
		await render(ServerUpdateCard, p);
		await expect
			.element(page.getByTestId('server-update-status'))
			.toMatchTextContent(/otomo 0\.2\.0 is available \(this server runs 0\.1\.0\)/);
		await expect
			.element(page.getByTestId('server-update-command'))
			.toMatchTextContent(/docker compose pull && docker compose up -d/);
		await expect
			.element(page.getByTestId('server-update-how'))
			.toMatchTextContent(/Make a backup first\./);
		await expect
			.element(page.getByRole('link', { name: 'Storage & backup' }))
			.toHaveAttribute('href', '/settings/backup');
		await page.getByTestId('server-update-notes').click();
		expect(calls).toEqual(['open https://github.com/nor0x/otomo/releases/tag/v0.2.0']);
	});

	it('points a binary install to the bare-metal guide', async () => {
		const { props: p } = props({
			status: 'available',
			latestVersion: '0.2.0',
			deployment: 'binary'
		});
		await render(ServerUpdateCard, p);
		await expect
			.element(page.getByTestId('server-update-how'))
			.toMatchTextContent(/bare-metal guide/);
		await expect.element(page.getByTestId('server-update-command')).not.toBeInTheDocument();
	});

	it('offers no check when checks are off or the desktop app updates the server', async () => {
		for (const status of ['disabled', 'managedByApp'] as const) {
			const { props: p } = props({ status, latestVersion: null, checkedAt: null });
			const screen = await render(ServerUpdateCard, p);
			await expect
				.element(page.getByTestId('server-update-status'))
				.toMatchTextContent(status === 'disabled' ? /Otomo:Updates:Check/ : /desktop app/);
			await expect.element(page.getByTestId('server-update-check')).not.toBeInTheDocument();
			await screen.unmount();
		}
	});
});

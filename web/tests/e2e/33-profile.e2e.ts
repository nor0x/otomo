import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 23 AF-10: the profile tab. Quick changes save a new agent version with a change note; a change made elsewhere
// after the user started a quick change shows the conflict message instead of overwriting it.

const headers = { 'X-Otomo-Client': 'web' };

type Version = { number: number; changeNote: string | null; isCurrent: boolean };

test('profile: blocks, give a skill, and a stale change', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const name = `Profiled ${Date.now()}`;
	const agent = await scriptedAgent(page.request, name, 'echo', { sandbox: true });
	const skills = (await (await page.request.get('/api/skills', { headers })).json()) as {
		name: string;
		enabled: boolean;
	}[];
	const enabled = skills.filter((s) => s.enabled);
	expect(enabled.length).toBeGreaterThanOrEqual(2);
	const [first, second] = enabled;

	// The rail's hover card and the agent space lead here.
	await page.goto(`/agents/${agent.id}/profile`);
	const header = page.getByTestId('agent-space-header');
	await expect(header.locator('[data-tab="profile"]')).toHaveAttribute('aria-current', 'page');
	const profile = page.getByTestId('agent-profile');
	await expect(profile).toContainText(name);
	await expect(profile).toContainText(`@${agent.slug}`);
	for (const block of ['knows', 'can', 'makes', 'routines', 'works-with', 'computer']) {
		await expect(page.getByTestId(`profile-${block}`)).toBeVisible();
	}
	await expect(page.getByTestId('profile-can')).toContainText('Web');
	await expect(page.getByTestId('profile-routine')).toHaveAttribute(
		'href',
		`/jobs/new?agentId=${agent.id}`
	);
	await page.screenshot({ path: info.outputPath('profile.png') });
	await expectAccessible(page, 'agent profile');

	// Give a skill: version 2 with the note.
	await page.getByTestId('profile-give-skill').click();
	const picker = page.getByRole('dialog');
	await picker.getByTestId('profile-pick').filter({ hasText: first.name }).first().click();
	await expect(page.getByText('Saved as version 2')).toBeVisible();
	await expect(page.getByTestId('profile-skill').filter({ hasText: first.name })).toBeVisible();
	const versions = (await (
		await page.request.get(`/api/agents/${agent.id}/versions`, { headers })
	).json()) as Version[];
	const current = versions.find((v) => v.isCurrent)!;
	expect(current.number).toBe(2);
	expect(current.changeNote).toBe(`Added skill ${first.name} from the profile`);

	// A change elsewhere while the picker is open: picking then shows the conflict and saves nothing.
	await page.getByTestId('profile-give-skill').click();
	await expect(picker.getByTestId('profile-pick').first()).toBeVisible();
	const got = await page.request.get(`/api/agents/${agent.id}`, { headers });
	const body = (await got.json()) as { currentVersion: { config: Record<string, unknown> } };
	const saved = await page.request.put(`/api/agents/${agent.id}/config`, {
		headers: { ...headers, 'If-Match': got.headers()['etag'] },
		data: {
			config: { ...body.currentVersion.config, instructions: 'Changed elsewhere.' },
			changeNote: 'Elsewhere'
		}
	});
	expect(saved.ok()).toBe(true);
	await picker.getByTestId('profile-pick').filter({ hasText: second.name }).first().click();
	await expect(page.getByTestId('profile-conflict')).toContainText(
		'Someone else changed this agent'
	);
	const after = (await (
		await page.request.get(`/api/agents/${agent.id}/versions`, { headers })
	).json()) as Version[];
	expect(after.find((v) => v.isCurrent)!.changeNote).toBe('Elsewhere');
	await page.getByTestId('profile-conflict').getByRole('button', { name: 'Reload' }).click();
	await expect(page.getByTestId('profile-conflict')).toBeHidden();

	// AF-14: the colleagues switch saves a version with its note.
	const colleagues = page.getByTestId('profile-colleagues');
	await expect(colleagues).toBeChecked();
	await colleagues.uncheck();
	await expect(page.getByText('Saved as version 4')).toBeVisible();
	await expect(colleagues).not.toBeChecked();
	const off = (await (
		await page.request.get(`/api/agents/${agent.id}/versions`, { headers })
	).json()) as Version[];
	expect(off.find((v) => v.isCurrent)!.changeNote).toBe(
		'Turned off knowing its colleagues from the profile'
	);
});

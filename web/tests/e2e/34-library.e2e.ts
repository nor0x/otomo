import { expectAccessible } from './axe.ts';
import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 23 AF-11: the Library. Its tiles lead to every page the old sidebar had (and to the Settings sections of
// output types, MCP servers and sandbox templates) and to the archived agents; Library pages filter by `?agent=`
// with a removable avatar chip; the inbox is grouped by agent.

const headers = { 'X-Otomo-Client': 'web' };

test('library: tiles lead to every former sidebar page and to archived agents', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const stamp = Date.now();
	const gone = await scriptedAgent(page.request, `Gone ${stamp}`, 'echo');
	expect((await page.request.post(`/api/agents/${gone.id}/archive`, { headers })).ok()).toBe(true);

	await page.getByTestId('rail').locator('[data-nav="library"]').click();
	await expect(page).toHaveURL(/\/library$/);
	await expect(page.getByRole('heading', { name: 'Library', level: 1 })).toBeVisible();
	await page.screenshot({ path: info.outputPath('library.png') });
	await expectAccessible(page, 'library');

	const pages: [string, RegExp, string][] = [
		['agents', /\/agents$/, 'Agents'],
		['artifacts', /\/artifacts$/, 'Artifacts'],
		['knowledge', /\/knowledge$/, 'Knowledge'],
		['skills', /\/skills$/, 'Skills'],
		['jobs', /\/jobs$/, 'Jobs'],
		['usage', /\/usage$/, 'Usage'],
		['logs', /\/logs$/, 'Logs']
	];
	for (const [tile, url, title] of pages) {
		await page.goto('/library');
		await page.locator(`[data-tile="${tile}"]`).click();
		await expect(page).toHaveURL(url);
		await expect(page.getByRole('heading', { name: title, level: 1 })).toBeVisible();
		// Library pages lead back.
		await expect(page.getByTestId('library-crumb')).toHaveAttribute('href', '/library');
	}
	for (const [tile, url] of [
		['output-types', /\/settings\/output-types$/],
		['sandbox-templates', /\/settings\/sandbox-templates$/]
	] as const) {
		await page.goto('/library');
		await page.locator(`[data-tile="${tile}"]`).click();
		await expect(page).toHaveURL(url);
	}

	await page.goto('/library');
	await page.getByTestId('library-archived').click();
	await expect(page).toHaveURL(/\/agents\?archived=true$/);
	await expect(page.getByText(`Gone ${stamp}`)).toBeVisible();
});

test('library: artifacts of one agent from its profile, and the inbox by agent', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const stamp = Date.now();
	const maker = await scriptedAgent(page.request, `Maker ${stamp}`, 'library', {
		builtins: ['publish_artifact']
	});
	const other = await scriptedAgent(page.request, `Other ${stamp}`, 'library', {
		builtins: ['publish_artifact']
	});
	for (const agent of [maker, other]) {
		const sent = await page.request.post(`/api/agents/${agent.id}/submissions`, {
			headers,
			data: { requestId: `lib-${agent.id}`, text: 'Write a note.', attachments: [] }
		});
		expect(sent.ok()).toBe(true);
	}
	await expect
		.poll(async () => {
			const list = (await (
				await page.request.get(`/api/artifacts?agentId=${other.id}`, { headers })
			).json()) as { items: unknown[] };
			return list.items.length;
		})
		.toBe(1);

	// The profile's "See all" opens the artifacts filtered to the agent, with its chip.
	await page.goto(`/agents/${maker.id}/profile`);
	await page
		.getByTestId('profile-makes')
		.getByRole('link', { name: /See all/ })
		.click();
	await expect(page).toHaveURL(new RegExp(`/artifacts\\?agent=${maker.id}$`));
	const chip = page.getByTestId('agent-filter-chip');
	await expect(chip).toContainText(`Maker ${stamp}`);
	const cards = page.getByTestId('artifact-gallery-card');
	await expect(cards).toHaveCount(1);
	await expect(cards.getByTestId('artifact-maker')).toHaveText(`Maker ${stamp}`);
	await expectAccessible(page, 'artifacts filtered by agent');

	// Removing the chip shows every agent's artifacts again.
	await chip.getByRole('button').click();
	await expect(page).toHaveURL(/\/artifacts$/);
	await expect(cards.filter({ hasText: 'Library note' })).toHaveCount(2, { timeout: 10_000 });
	await expect(page.getByTestId('agent-filter')).toBeVisible();

	// Jobs, usage and logs take the same filter.
	await page.goto(`/usage?agent=${maker.id}`);
	await expect(page.getByTestId('agent-filter-chip')).toContainText(`Maker ${stamp}`);
	await expect(page.getByTestId('usage-agent-total')).toContainText(/[1-9]\d* calls/);
	await page.goto(`/jobs?agent=${maker.id}`);
	await expect(page.getByTestId('agent-filter-chip')).toContainText(`Maker ${stamp}`);
	await page.goto(`/logs?agent=${maker.id}`);
	await expect(page.getByTestId('agent-filter-chip')).toContainText(`Maker ${stamp}`);
});

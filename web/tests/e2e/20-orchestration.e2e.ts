import { expect, test, type APIRequestContext } from './fixtures.ts';
import { scriptedAgent, signIn, withRunningNow } from './helpers.ts';

// Spec 17 OR-07: a lead agent delegates to a helper and waits. The parent thread shows the delegation card, the child
// thread a breadcrumb back, the inbox labels the helper's question "delegated by", and the overview shows both
// agents' status and the running runs. The lead's script names the helper by its slug `delegation-helper`.

const headers = { 'X-Otomo-Client': 'web' };

/** The helper agent; a rerun of this file reuses it, so its slug stays `delegation-helper`. */
async function helperAgent(request: APIRequestContext): Promise<{ id: string; slug: string }> {
	const page = (await (await request.get('/api/agents?limit=200', { headers })).json()) as {
		items: { id: string; slug: string }[];
	};
	const agents = page.items;
	return (
		agents.find((a) => a.slug === 'delegation-helper') ??
		(await scriptedAgent(request, 'Delegation helper', 'delegation-helper'))
	);
}

test('orchestration: delegation card, breadcrumb and workspace overview', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const helper = await helperAgent(page.request);
	expect(helper.slug).toBe('delegation-helper');
	const lead = await scriptedAgent(page.request, 'Delegation lead', 'delegation-lead', {
		delegation: true
	});

	// The lead delegates; the parent thread shows a card linking to the child thread.
	await page.goto(`/agents/${lead.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Summarize the release notes.');
	await composer.press('Enter');
	const card = page.getByTestId('delegation-card');
	await expect(card).toBeVisible();
	await expect(card).toContainText('Delegated to Delegation helper');
	await expect(card).toContainText('Summarize the release notes in two sentences.');
	await expect(card).toHaveAttribute('data-status', 'WaitingForInput');
	const parentUrl = page.url();
	await page.screenshot({ path: info.outputPath('delegation-card.png') });

	// The overview: the lead runs (waiting for the helper), the helper waits for an answer; both runs are listed.
	await withRunningNow(page.request);
	await page.goto('/');
	// In the room the lead works (a dashed line joins it to its delegate); the helper needs the user.
	const leadCard = page.locator(
		`[data-testid="room-agent"][data-agent="${lead.id}"][data-group="working"]`
	);
	const helperCard = page.locator(
		`[data-testid="room-agent"][data-agent="${helper.id}"][data-group="needs"]`
	);
	await expect(leadCard.getByTestId('room-bubble')).toContainText('delegate_to_agent');
	await expect(helperCard.getByTestId('room-need')).toContainText(
		'How long should the summary be?'
	);
	await expect(page.getByTestId('room-delegation')).toHaveCount(1);
	const running = page.getByTestId('running-now');
	await expect(running.locator(`[data-testid="running-run"][data-agent="${lead.id}"]`)).toHaveCount(
		1
	);
	const childRow = running.locator(`[data-testid="running-run"][data-agent="${helper.id}"]`);
	await expect(childRow).toHaveCount(1);
	await expect(childRow).toContainText('delegated');
	await expect(page.getByTestId('inbox-summary')).toHaveAttribute('data-count', /[1-9]\d*/);
	await page.screenshot({ path: info.outputPath('overview.png') });
	await page.setViewportSize({ width: 390, height: 800 });
	await expect(helperCard).toBeVisible();
	await page.screenshot({ path: info.outputPath('overview-mobile.png'), fullPage: true });
	await page.setViewportSize({ width: 1280, height: 900 });

	// The inbox names who delegated the question.
	await page.goto('/inbox');
	const item = page
		.getByTestId('inbox-item')
		.filter({ hasText: 'How long should the summary be?' });
	await expect(item).toHaveCount(1);
	await expect(item.getByTestId('delegated-by')).toHaveText('delegated by Delegation lead');

	// The child thread has a breadcrumb back to the lead's thread; answering there finishes both runs.
	await page.goto(parentUrl);
	await card.click();
	await expect(page).toHaveURL(new RegExp(`/agents/${helper.id}/threads/[0-9a-f-]{36}$`));
	const breadcrumb = page.getByTestId('thread-breadcrumb');
	await expect(breadcrumb).toContainText('Delegated by');
	await expect(breadcrumb).toContainText('Delegation lead');
	await page.setViewportSize({ width: 390, height: 800 });
	await page.screenshot({ path: info.outputPath('child-thread-mobile.png') });
	await page.setViewportSize({ width: 1280, height: 900 });
	await page.getByTestId('option-short').click();
	await expect(page.getByText('Two short sentences: the release is ready.')).toBeVisible();

	await breadcrumb.getByRole('link').click();
	await expect(page).toHaveURL(parentUrl);
	await expect(page.getByText("The helper's summary is in: the release is ready.")).toBeVisible();
	await expect(card).toHaveAttribute('data-status', 'Completed');

	// The editor shows the delegation section now that the feature is available.
	await page.goto(`/agents/${lead.id}/settings/delegation`);
	const section = page.getByTestId('section-delegation');
	await expect(section.getByTestId('delegation-enabled')).toBeChecked();
	await expect(section.getByTestId('delegation-scope')).toHaveText(
		'Any enabled agent (none ticked).'
	);
	await expect(section.getByTestId('workspace-control-enabled')).not.toBeChecked();
	await page.screenshot({ path: info.outputPath('editor-delegation.png') });
});

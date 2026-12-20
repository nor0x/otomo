import { expect, test } from './fixtures.ts';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 27 OU-07: the agent editor's "Interactive UI in chat" switch shows the section's size and saves `ui`
// with the repair attempts set under Advanced.

const headers = { 'X-Otomo-Client': 'web' };

test('openui: interactive UI in the agent editor', async ({ page }) => {
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'UI editor agent', 'slow');
	await page.goto(`/agents/${agent.id}/settings/output`);
	const section = page.getByTestId('section-output');

	await expect(section.getByTestId('ui-inline-tokens')).toHaveText(
		/^Adds about [\d,.\s ]+ tokens to every request\.$/
	);
	await expect(section.getByTestId('ui-advanced')).toHaveCount(0);
	await section.getByLabel('Interactive UI in chat').check();
	await section.getByTestId('ui-advanced').locator('summary').click();
	await section.getByLabel('Repair attempts').fill('2');
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(page.getByTestId('save-bar')).toBeHidden();

	const saved = (await (await page.request.get(`/api/agents/${agent.id}`, { headers })).json()) as {
		currentVersion: { config: { ui: { inline: boolean; maxRepairs: number } } };
	};
	expect(saved.currentVersion.config.ui).toEqual({ inline: true, maxRepairs: 2 });

	// Out of range is the server's error, shown at the field.
	await section.getByLabel('Repair attempts').fill('5');
	await page.getByRole('button', { name: 'Save' }).click();
	await expect(section).toContainText('UI repairs must be between 0 and 3.');
});

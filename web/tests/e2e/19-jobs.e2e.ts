import { expect, test } from '@playwright/test';
import { scriptedAgent, signIn } from './helpers.ts';

// Spec 16 JB-07: create a daily job with the cron builder, run it now with a variable, see its thread.

test('create a daily job, run now, see the thread', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/jobs');
	const agent = await scriptedAgent(page.request, 'Briefing bot', 'jobs');
	await page.reload();
	await page.getByRole('link', { name: 'New job' }).first().click();
	await expect(page).toHaveURL(/\/jobs\/new$/);

	// The job: a template with a run variable and a built-in, previewed while typing.
	const form = page.getByTestId('job-form');
	await form.getByLabel('Agent').selectOption({ label: 'Briefing bot' });
	await form.getByLabel('Name', { exact: true }).fill('Morning brief');
	await form.getByLabel('Prompt template').fill('Write the morning brief about {{topic}} for ');
	await form.getByRole('button', { name: 'date', exact: true }).click();
	await expect(form.getByLabel('Prompt template')).toHaveValue(
		'Write the morning brief about {{topic}} for {{date}}'
	);
	const preview = page.getByTestId('template-preview');
	await expect(preview).toContainText('Asked when run by hand: topic');
	await expect(preview).toContainText(/about \{\{topic\}\} for \d{4}-\d{2}-\d{2}/);
	await expect(preview).not.toContainText('never get a value');
	await form.getByRole('button', { name: 'Create job' }).click();
	await expect(page).toHaveURL(/\/jobs\/[0-9a-f-]{36}$/);
	const jobId = page.url().split('/').pop()!;

	// A daily schedule at 07:30 in Berlin, with the next five runs shown before saving.
	const triggers = page.getByTestId('job-triggers');
	await triggers.getByRole('button', { name: 'Schedule', exact: true }).click();
	const builder = triggers.getByTestId('cron-builder');
	await builder.getByLabel('Repeat').selectOption({ label: 'Every day' });
	await builder.getByLabel('Time', { exact: true }).fill('07:30');
	await builder.getByLabel('Time zone').fill('Europe/Berlin');
	const next = builder.getByTestId('cron-preview');
	await expect(next).toContainText('Next runs (Europe/Berlin)');
	await expect(next.locator('li')).toHaveCount(5);
	await expect(next.locator('li').first()).toContainText('07:30');
	await page.screenshot({ path: info.outputPath('job-schedule.png') });
	await triggers.getByRole('button', { name: 'Save schedule' }).click();
	const schedule = triggers.locator('[data-testid="job-trigger"][data-kind="Cron"]');
	await expect(schedule).toContainText('Daily 07:30 Europe/Berlin');
	await expect(schedule).toContainText('30 7 * * *');

	// Run now asks for the template's variable.
	await page.getByTestId('job-run-now').click();
	const dialog = page.getByTestId('run-now-dialog');
	await dialog.getByLabel('topic').fill('rust');
	await dialog.getByRole('button', { name: 'Run', exact: true }).click();
	const history = page.getByTestId('job-history');
	const run = history.getByTestId('job-run').first();
	await expect(run.getByTestId('job-run-status')).toHaveAttribute('data-status', 'Succeeded', {
		timeout: 20_000
	});
	await expect(run).toContainText('Manual');
	await page.screenshot({ path: info.outputPath('job-editor.png'), fullPage: true });
	await page.setViewportSize({ width: 390, height: 844 });
	await page.screenshot({ path: info.outputPath('job-editor-phone.png'), fullPage: true });
	await page.setViewportSize({ width: 1280, height: 900 });

	// The jobs list shows the schedule in words and the last run.
	await page.goto('/jobs');
	const row = page.getByTestId('job-row').filter({ hasText: 'Morning brief' });
	await expect(row).toContainText('Briefing bot · Daily 07:30 Europe/Berlin');
	await expect(row.getByTestId('job-run-status')).toHaveAttribute('data-status', 'Succeeded');
	await page.setViewportSize({ width: 390, height: 844 });
	await page.screenshot({ path: info.outputPath('jobs-phone.png') });
	await page.setViewportSize({ width: 1280, height: 900 });

	// The agent's settings list its jobs.
	await page.goto(`/agents/${agent.id}/settings/jobs`);
	await expect(page.getByTestId('section-jobs')).toContainText('Morning brief');

	// The run's thread: the rendered prompt and the answer.
	await page.goto(`/jobs/${jobId}`);
	await page.getByTestId('job-history').getByTestId('job-run-thread').first().click();
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/threads/[0-9a-f-]{36}$`));
	await expect(page.getByTestId('user-message')).toContainText(
		/Write the morning brief about rust for \d{4}-\d{2}-\d{2}/
	);
	await expect(page.getByTestId('assistant-message')).toContainText(
		'Here is the morning brief: all quiet.'
	);
	await page.screenshot({ path: info.outputPath('job-thread.png') });
});

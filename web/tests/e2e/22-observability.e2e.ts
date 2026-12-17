import { expect, test, type APIRequestContext, type Page } from './fixtures.ts';
import { owner, scriptedAgent, signIn } from './helpers.ts';

// Spec 18 OB-07: the run trace (page and chat panel), logs (global, per run, per agent, live tail), usage and
// Settings → Diagnostics, on fixture runs of the scripts `observability` (a tool call and $0.62 of tokens) and
// `observability-error` (a model call that fails). Phone widths (390 px) are screenshotted for review.

const headers = { 'X-Otomo-Client': 'web' };

async function send(page: Page, agentId: string, text: string): Promise<void> {
	await page.goto(`/agents/${agentId}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill(text);
	await composer.press('Enter');
	await expect(page).toHaveURL(/\/threads\/[0-9a-f-]{36}$/);
}

async function latestRun(
	request: APIRequestContext,
	agentId: string,
	status: string
): Promise<string> {
	let id = '';
	await expect
		.poll(async () => {
			const response = await request.get(`/api/agents/${agentId}/runs?limit=1`, { headers });
			const page = (await response.json()) as { items: { id: string; status: string }[] };
			id = page.items[0]?.id ?? '';
			return page.items[0]?.status;
		})
		.toBe(status);
	return id;
}

async function phone(page: Page, name: string, info: { outputPath: (n: string) => string }) {
	await page.setViewportSize({ width: 390, height: 844 });
	await page.screenshot({ path: info.outputPath(`${name}-390.png`), fullPage: true });
	// Nothing may scroll sideways at phone width.
	const overflow = await page.evaluate(
		() => document.documentElement.scrollWidth - document.documentElement.clientWidth
	);
	expect(overflow, `${name} scrolls sideways at 390 px`).toBeLessThanOrEqual(0);
	await page.setViewportSize({ width: 1280, height: 900 });
}

test('trace: a run in the chat panel and on its own page', async ({ page }, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Tracer', 'observability', {
		builtins: ['update_plan']
	});
	await send(page, agent.id, 'Plan and report, please.');
	await expect(page.getByText('Traced and done.')).toBeVisible();
	const runId = await latestRun(page.request, agent.id, 'Completed');

	// The header's Trace button opens the thread's newest run beside the chat.
	await page.getByTestId('thread-trace').click();
	const panel = page.getByTestId('trace-panel');
	await expect(panel.getByTestId('run-trace')).toHaveAttribute('data-status', 'Completed');
	await expect(panel.locator('[data-testid=trace-row][data-kind=ToolCall]')).toContainText(
		'update_plan'
	);
	await expect(panel.locator('[data-testid=trace-row][data-kind=Step]')).toHaveCount(2);
	await expect(panel.getByTestId('trace-run-picker')).toHaveValue(runId);

	// Its own page: totals, the waterfall, details as text, links to the chat and the run's logs.
	await panel.getByRole('link', { name: 'Open the full trace' }).click();
	await expect(page).toHaveURL(`/runs/${runId}`);
	await expect(page.getByTestId('trace-panel')).toBeHidden();
	const trace = page.getByRole('main').getByTestId('run-trace');
	await expect(trace.getByTestId('trace-cost')).toHaveText('$0.62');
	await expect(trace.getByTestId('trace-status')).toHaveText('Completed');
	await expect(trace.getByTestId('trace-bar').first()).toBeVisible();
	await expect(trace.getByTestId('trace-legend')).toContainText('Tool call');
	const tool = trace.locator('[data-testid=trace-row][data-kind=ToolCall]');
	await tool.getByRole('button').click();
	const args = tool.getByTestId('trace-arguments');
	await expect(args).toContainText('"text": "Collect the <b>numbers</b>"');
	await expect(args.locator('b')).toHaveCount(0);
	await expect(trace.getByTestId('trace-thread-link')).toHaveAttribute(
		'href',
		new RegExp(`/agents/${agent.id}/threads/`)
	);
	await phone(page, 'trace', info);

	await trace.getByTestId('trace-logs-link').click();
	await expect(page).toHaveURL(`/logs?runId=${runId}`);
	await expect(page.getByTestId('logs-run-filter')).toContainText(runId.slice(0, 8));

	// The composer's /trace opens the same panel.
	await page.goto(`/agents/${agent.id}`);
	await expect(page).toHaveURL(/\/threads\//);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('/trace');
	await composer.press('Enter');
	await expect(page.getByTestId('trace-panel').getByTestId('run-trace')).toBeVisible();
});

test('logs: a failed run, its trace, live tail, search and the agent logs page', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/agents');
	const agent = await scriptedAgent(page.request, 'Broken logger', 'observability-error');
	await send(page, agent.id, 'This will fail.');
	const runId = await latestRun(page.request, agent.id, 'Failed');
	// The runtime's own line (case-sensitive, unlike the provider's "Model call of run … failed").
	const failedLine = new RegExp(`Run ${runId} failed: `);

	await page.goto(`/runs/${runId}`);
	const trace = page.getByTestId('run-trace');
	await expect(trace.getByTestId('trace-status')).toHaveText('Failed');
	await expect(trace.locator('[data-testid=trace-row][data-kind=Error]')).toBeVisible();

	// The run's logs; the live tail picks up the event once the database sink has written it.
	await trace.getByTestId('trace-logs-link').click();
	await expect(page).toHaveURL(`/logs?runId=${runId}`);
	await page.getByTestId('logs-tail').click();
	await expect(page.getByTestId('logs-tail')).toHaveAttribute('aria-pressed', 'true');
	const row = page.getByTestId('log-row').filter({ hasText: failedLine });
	await expect(row).toBeVisible({ timeout: 15_000 });
	await row.getByRole('button').click();
	const details = row.getByTestId('log-details');
	await expect(details.getByRole('link', { name: runId })).toHaveAttribute(
		'href',
		`/runs/${runId}`
	);
	await expect(details.getByRole('link', { name: 'Broken logger' })).toHaveAttribute(
		'href',
		`/agents/${agent.id}/activity/logs`
	);
	await phone(page, 'logs', info);

	// The agent's logs (its Activity tab, spec 23 §7.3): search, level filter.
	await page.goto(`/agents/${agent.id}/logs`);
	await expect(page).toHaveURL(new RegExp(`/agents/${agent.id}/activity/logs$`));
	await expect(page.getByRole('heading', { name: 'Broken logger', level: 1 })).toBeVisible();
	await expect(page.getByTestId('log-row').filter({ hasText: failedLine })).toBeVisible();
	await page.getByTestId('logs-search').fill('no-such-message-anywhere');
	await expect(page.getByText('No log events match these filters')).toBeVisible();
	await page.getByTestId('logs-search').fill('FAILED');
	await expect(page.getByTestId('log-row').filter({ hasText: failedLine })).toBeVisible();
	await page.getByTestId('logs-level').selectOption('Warning');
	await expect(page.locator('[data-testid=log-row][data-level=Information]')).toHaveCount(0);

	// The thread menu links here too.
	await page.goto('/logs');
	await expect(page.getByTestId('logs-list')).toBeVisible();
	await expect(page.getByTestId('log-row').first()).toBeVisible();
});

test('usage: totals, per-day chart and table, agents and models; the dashboard widget', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/usage');
	const usage = page.getByTestId('usage-page');
	await expect(usage.getByTestId('usage-tile-cost').first()).toHaveText(/^\$\d/);
	const tracer = usage.getByTestId('usage-agents').getByTestId('usage-row').filter({
		hasText: 'Tracer'
	});
	// $0.62 for the run, plus the thread title when it is made with the agent's own (scripted) model.
	await expect(tracer).toBeVisible();
	const cost = Number((await tracer.locator('td').last().innerText()).replace(/[$,]/g, ''));
	expect(cost).toBeGreaterThanOrEqual(0.62);
	await expect(usage.getByTestId('usage-models')).toContainText('observability');
	await expect(usage.getByTestId('column-chart')).toBeVisible();

	// Hovering a column shows its values by agent (today's column is the last one).
	await usage.getByTestId('chart-column').last().hover();
	await expect(usage.getByTestId('chart-tooltip')).toContainText('Tracer');

	// Table view of the same numbers, by model, in tokens.
	await usage.getByTestId('usage-measure-tokens').click();
	await usage.getByTestId('usage-split-model').click();
	await usage.getByTestId('usage-table-toggle').click();
	const table = usage.getByTestId('usage-day-table');
	await expect(table.getByRole('columnheader', { name: 'observability' })).toBeVisible();
	await page.getByTestId('usage-period-7d').click();
	await expect(page.getByTestId('usage-period-7d')).toHaveAttribute('aria-pressed', 'true');
	// A header and the 7 or 8 local days the last 7 × 24 hours touch.
	await expect.poll(() => table.getByRole('row').count()).toBeGreaterThanOrEqual(8);
	await usage.getByTestId('usage-table-toggle').click();
	await phone(page, 'usage', info);

	// The dashboard's usage widget shows real figures.
	const current = await page.request.get('/api/preferences/layout', { headers });
	const original = ((await current.json()) as { value: Record<string, unknown> }).value;
	const home = (original.home ?? { widgets: [] }) as { widgets: unknown[] };
	const put = await page.request.put('/api/preferences/layout', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: {
			...original,
			home: {
				...home,
				widgets: [
					{ id: 'usage-e2e', type: 'usage', size: 'md', options: { range: '30d' } },
					...home.widgets
				]
			}
		}
	});
	expect(put.ok(), await put.text()).toBe(true);
	await page.goto('/');
	// The default board has a usage widget of its own; this one comes first.
	const widget = page.getByTestId('usage-widget').first();
	await expect(widget).toHaveAttribute('data-range', '30d');
	await expect(widget.getByTestId('usage-widget-cost')).toHaveText(/^\$\d/);
	await expect(widget.getByTestId('column-chart')).toBeVisible();
	const restore = await page.request.put('/api/preferences/layout', {
		headers: { ...headers, 'If-Match': put.headers()['etag'] },
		data: original
	});
	expect(restore.ok(), await restore.text()).toBe(true);
});

test('diagnostics: server facts and the bundle download after the password', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/settings/diagnostics');
	const overview = page.getByTestId('diagnostics-overview');
	await expect(overview.getByTestId('diagnostics-database')).toContainText('Sqlite');
	await expect(overview.getByTestId('diagnostics-version')).not.toBeEmpty();
	await expect(overview.getByTestId('diagnostics-scheduler')).toContainText(/\d+ of \d+/);
	await expect(page.getByTestId('diagnostics-tasks')).toBeVisible();

	await overview.getByTestId('diagnostics-bundle').click();
	const reauth = page.getByTestId('reauth-dialog');
	await expect(reauth).toBeVisible();
	await reauth.getByLabel('Password').fill(owner.password);
	const downloaded = page.waitForEvent('download');
	await page.getByTestId('reauth-submit').click();
	const download = await downloaded;
	expect(download.suggestedFilename()).toMatch(/^otomo-diagnostics-\d{8}-\d{6}\.zip$/);
	await expect(reauth).toHaveCount(0);
	await phone(page, 'diagnostics', info);
});

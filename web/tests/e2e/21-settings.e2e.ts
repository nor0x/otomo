import { expect, test, type Page } from './fixtures.ts';
import { owner, resetLayout, scriptedAgent, signIn } from './helpers.ts';

// Spec 20: settings and customization. Preferences live on the server, so a change made in one client applies live in
// every other open client of the same user (ST-03). The overview is a dashboard of widgets the user edits, and the
// sidebar shows the shortcuts and the agents of the `layout` preference (ST-04; layout version 2 of spec 23).

const headers = { 'X-Otomo-Client': 'web' };

test('settings: an appearance change applies live in a second open client', async ({
	page,
	context
}) => {
	await page.setViewportSize({ width: 1280, height: 800 });
	await signIn(page, '/settings/appearance');
	const other = await context.newPage();
	await other.setViewportSize({ width: 1280, height: 800 });
	await other.goto('/');
	await expect(other.getByRole('heading', { level: 1 }).first()).toBeVisible();

	await page.getByTestId('accent-teal').click();
	await expect(page.locator('html')).toHaveCSS('--accent-hue', '185');
	await expect(other.locator('html')).toHaveCSS('--accent-hue', '185');

	await page.getByTestId('chat-width-wide').click();
	await expect(other.locator('html')).toHaveCSS('--chat-width', '64rem');

	// A custom accent color: the palette takes its OKLCH hue, in every client.
	await page.getByTestId('accent-custom').fill('#0000ff');
	await expect(page.locator('html')).toHaveCSS('--accent-hue', '264.1');
	await expect(other.locator('html')).toHaveCSS('--accent-hue', '264.1');
	await expect(page.getByTestId('accent-custom-hint')).toContainText('#0000ff');

	// The avatar look: the previews and every avatar draw in it, also in the other client.
	await page.getByTestId('avatar-look-mono').click();
	await expect(page.getByTestId('avatar-look-mono')).toHaveAttribute('aria-pressed', 'true');
	await expect(page.getByTestId('avatar-motion-preview').locator('[data-avatar]')).toHaveAttribute(
		'data-look',
		'mono'
	);
	await expect
		.poll(async () => {
			const saved = await page.request.get('/api/preferences/appearance', { headers });
			return ((await saved.json()) as { value: { avatarLook?: string; accent?: string } }).value;
		})
		.toMatchObject({ avatarLook: 'mono', accent: '#0000ff' });

	// Ink brings its own outline; flat avatars can have one in the text color.
	await expect(page.getByTestId('avatar-outline')).toBeDisabled();
	await page.getByTestId('avatar-look-flat').click();
	await page.getByTestId('avatar-outline').check();
	await expect(page.getByTestId('avatar-motion-preview').locator('[data-avatar]')).toHaveAttribute(
		'data-outline',
		''
	);

	// Back to the defaults, so later files see the look they expect.
	await page.getByTestId('avatar-outline').uncheck();
	await page.getByTestId('avatar-look-shaded').click();
	await page.getByTestId('accent-violet').click();
	await page.getByTestId('chat-width-normal').click();
	await expect(other.locator('html')).toHaveCSS('--accent-hue', '265');
	await expect(other.locator('html')).toHaveCSS('--chat-width', '48rem');
	await other.close();
});

test('settings: chat preferences change how the composer sends', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 800 });
	await signIn(page, '/settings/chat');
	await page.getByTestId('chat-defaultSubmitMode-queue').click();
	await expect
		.poll(async () => {
			const saved = await page.request.get('/api/preferences/chat', { headers });
			return ((await saved.json()) as { value: { defaultSubmitMode?: string } }).value
				.defaultSubmitMode;
		})
		.toBe('queue');
	await expect(page.getByTestId('chat-defaultSubmitMode-queue')).toHaveAttribute(
		'aria-pressed',
		'true'
	);
	await page.reload();
	await expect(page.getByTestId('chat-defaultSubmitMode-queue')).toHaveAttribute(
		'aria-pressed',
		'true'
	);
	await page.getByTestId('chat-defaultSubmitMode-steer').click();
	await expect(page.getByTestId('chat-defaultSubmitMode-steer')).toHaveAttribute(
		'aria-pressed',
		'true'
	);
});

const widgetIds = (page: Page) =>
	page.getByTestId('widget').evaluateAll((nodes) => nodes.map((n) => n.getAttribute('data-id')));

test('layout: add an artifact widget, reorder and resize, and it persists', async ({
	page
}, info) => {
	// Tall enough that dragging never scrolls the page (a scroll mid-drag cancels HTML drag and drop).
	await page.setViewportSize({ width: 1280, height: 1600 });
	await signIn(page, '/');
	await resetLayout(page.request);
	// 16-artifacts published the artifacts this file shows (files run in name order on one server).
	const artifacts = (await (
		await page.request.get('/api/artifacts?limit=1', { headers })
	).json()) as { items: { id: string; title: string }[] };
	expect(artifacts.items.length, 'run 16-artifacts first').toBeGreaterThan(0);
	const artifact = artifacts.items[0];
	await page.reload();
	// The default board of spec 23 §4.5.
	await expect.poll(() => widgetIds(page)).toEqual(['jobs', 'artifacts', 'usage']);

	await page.getByTestId('layout-edit').click();
	await page.getByTestId('layout-add').click();
	await expect(page.getByTestId('widget-pick-agentGrid')).toHaveCount(0);
	await page.getByTestId('widget-pick-artifact').click();
	const config = page.getByTestId('widget-config');
	await expect(config.getByTestId('widget-config-save')).toBeDisabled();
	await config.getByTestId('widget-artifact').selectOption(artifact.id);
	await config.getByLabel('Title (optional)').fill('Daily report');
	await config.getByTestId('widget-config-save').click();
	await expect.poll(() => widgetIds(page)).toEqual(['jobs', 'artifacts', 'usage', 'w4']);

	// Reorder with the keyboard way (move up) and by dragging, then resize.
	const added = page.locator('[data-testid="widget"][data-id="w4"]');
	await added.getByTestId('widget-move-up').click();
	await expect.poll(() => widgetIds(page)).toEqual(['jobs', 'artifacts', 'w4', 'usage']);
	// A synthetic drag does not drop after scrolling, and earlier specs leave many agents above the board: keep the
	// source and the target on screen together.
	const viewport = page.viewportSize()!;
	await page.setViewportSize({ width: viewport.width, height: 4000 });
	await page
		.locator('[data-testid="widget"][data-id="usage"]')
		.getByTestId('widget-drag')
		.dragTo(page.locator('[data-testid="widget"][data-id="jobs"]'), {
			targetPosition: { x: 24, y: 24 }
		});
	await expect.poll(() => widgetIds(page)).toEqual(['usage', 'jobs', 'artifacts', 'w4']);
	await page.setViewportSize(viewport);
	await added.getByTestId('widget-size').click();
	await page.getByRole('menuitem', { name: 'Full width' }).click();
	await expect(added).toHaveAttribute('data-size', 'full');
	await page.screenshot({ path: info.outputPath('layout-editing.png'), fullPage: true });
	await page.getByTestId('layout-save').click();
	await expect(page.getByText('Layout saved.')).toBeVisible();
	await expect(page.getByTestId('dashboard')).toHaveAttribute('data-editing', 'false');

	await page.reload();
	await expect.poll(() => widgetIds(page)).toEqual(['usage', 'jobs', 'artifacts', 'w4']);
	await expect(added).toHaveAttribute('data-size', 'full');
	await expect(added.getByRole('heading', { name: 'Daily report' })).toBeVisible();
	await expect(added.getByTestId('artifact-renderer')).toBeVisible();

	// Phones show every widget full width.
	await page.setViewportSize({ width: 390, height: 844 });
	const widths = await page
		.getByTestId('widget')
		.evaluateAll((nodes) => nodes.map((n) => Math.round(n.getBoundingClientRect().width)));
	expect(new Set(widths).size).toBe(1);
	await page.screenshot({ path: info.outputPath('layout-390.png'), fullPage: true });
	await page.getByTestId('layout-edit').click();
	await page.screenshot({ path: info.outputPath('layout-390-editing.png'), fullPage: true });
	await page.getByRole('button', { name: 'Cancel' }).click();

	// The room's option hides the board.
	await page.setViewportSize(viewport);
	await page.goto('/settings/layout');
	await page.getByTestId('room-board').uncheck();
	await page.goto('/');
	await expect(page.getByTestId('dashboard')).toHaveCount(0);

	await resetLayout(page.request);
});

test('layout: widget types and shortcuts from a newer server are ignored', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 800 });
	await signIn(page, '/settings');
	await page.route('**/api/preferences/layout', async (route) => {
		if (route.request().method() !== 'GET') return route.fallback();
		await route.fulfill({
			status: 200,
			headers: { 'content-type': 'application/json', etag: '"7"' },
			body: JSON.stringify({
				key: 'layout',
				isDefault: false,
				value: {
					version: 2,
					rail: { agentIds: [], expanded: true, shortcuts: ['jobs', 'calendar'] },
					room: { showResting: false, board: true },
					home: {
						widgets: [
							{ id: 'w1', type: 'weather', size: 'sm', options: { city: 'Vienna' } },
							{ id: 'w2', type: 'markdown', size: 'md', options: { content: '## Hello there' } }
						]
					}
				}
			})
		});
	});
	await page.goto('/');
	await expect.poll(() => widgetIds(page)).toEqual(['w2']);
	await expect(page.getByRole('heading', { name: 'Hello there' })).toBeVisible();
	const nav = page.getByTestId('rail').getByTestId('nav-items').locator('a');
	await expect(nav).toHaveText(['Jobs', 'Settings']);
	await page.unroute('**/api/preferences/layout');
});

test('layout: the shortcuts of the rail and the expanded rail persist', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 800 });
	await signIn(page, '/settings/layout');
	await resetLayout(page.request);
	await page.reload();
	// The default (spec 23 §4.5): Inbox and Library below the agents, then Settings; the rail collapsed.
	const rail = page.getByTestId('rail');
	await expect(rail).toHaveAttribute('data-expanded', 'false');
	const nav = rail.getByTestId('nav-items').locator('[data-nav]');
	await expect(nav).toHaveCount(3);

	await page.getByTestId('shortcut-show-skills').check();
	await expect(nav).toHaveCount(4);
	await page.getByTestId('shortcut-up-skills').click();
	await expect(nav.nth(1)).toHaveAttribute('data-nav', 'skills');
	await page.getByTestId('shortcut-show-inbox').uncheck();
	await expect(nav).toHaveCount(3);
	await expect(nav.first()).toHaveAttribute('data-nav', 'skills');

	await rail.getByTestId('rail-toggle').click();
	await expect(rail).toHaveAttribute('data-expanded', 'true');
	await expect(page.getByTestId('rail-expanded')).toBeChecked();

	await page.reload();
	await expect(rail).toHaveAttribute('data-expanded', 'true');
	await expect(nav).toHaveCount(3);
	await expect(nav.first()).toHaveAttribute('data-nav', 'skills');
	await page.getByTestId('rail-expanded').uncheck();
	await expect(rail).toHaveAttribute('data-expanded', 'false');
	await nav.first().click();
	await expect(page).toHaveURL(/\/skills$/);

	await resetLayout(page.request);
});

test('layout: an agent changes the layout after approval, with a before/after preview', async ({
	page
}, info) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	await resetLayout(page.request);
	// Approval mode Never: workspace-control calls ask anyway (spec 15 §6.1 rule 2).
	const agent = await scriptedAgent(page.request, `Layout designer ${Date.now()}`, 'layout', {
		workspaceControl: true
	});
	await page.goto(`/agents/${agent.id}/threads/new`);
	const composer = page.getByLabel('Message', { exact: true });
	await composer.fill('Put my standup notes on the board.');
	await composer.press('Enter');

	const approval = page.locator('[data-testid="input-card"][data-kind="Approval"]');
	await expect(approval).toHaveAttribute('data-status', 'pending');
	await expect(approval.getByTestId('approval-summary')).toContainText(
		'Change the layout (rail, room and board) of Ada Lovelace.'
	);
	const preview = approval.getByTestId('approval-preview');
	await expect(preview.getByTestId('preview-before-widgets').locator('li')).toHaveText([
		'Upcoming jobs · Medium (half)',
		'Pinned artifacts · Medium (half)',
		'Usage · Small (a quarter)'
	]);
	await expect(preview.getByTestId('preview-after-widgets').locator('li')).toHaveText([
		'Usage · Full width',
		'Notes “Standup” · Medium (half)'
	]);
	await expect(preview.getByTestId('preview-after')).toContainText('Rail with names and activity');
	await expect(preview.getByTestId('preview-before')).toContainText('Rail with avatars only');
	await expect(approval.getByTestId('approve-thread')).toHaveCount(0);
	await page.screenshot({ path: info.outputPath('layout-approval.png') });
	await approval.getByTestId('approve').click();
	await expect(approval).toHaveAttribute('data-status', 'resolved');

	// The change shows live: the rail expands and the board has the notes.
	await expect(page.getByTestId('rail')).toHaveAttribute('data-expanded', 'true');
	await page.goto('/');
	await expect.poll(() => widgetIds(page)).toEqual(['usage', 'notes']);
	await expect(page.getByRole('heading', { name: 'Agenda' })).toBeVisible();

	await resetLayout(page.request);
});

test('slash commands: /summarize expands its template, scoped commands stay with their agent', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/');
	const stamp = Date.now();
	const writer = await scriptedAgent(page.request, `Writer ${stamp}`, 'commands');
	const other = await scriptedAgent(page.request, `Other ${stamp}`, 'commands');
	await page.goto('/settings/slash-commands');
	const name = `summarize-${stamp % 100000}`;
	const scoped = `review-${stamp % 100000}`;

	// A built-in name is refused in the form, before the server would refuse it too.
	await page.getByTestId('command-new').click();
	const editor = page.getByTestId('command-editor');
	await editor.getByLabel('Name').fill('stop');
	await expect(editor.getByText('/stop is a built-in command.')).toBeVisible();
	await expect(page.getByTestId('command-save')).toBeDisabled();

	await editor.getByLabel('Name').fill(name);
	await editor.getByLabel('Description').fill('Summarize text');
	await editor.getByLabel('Prompt template').fill('Summarize for {{agent.name}}:\n\n{{input}}');
	await page.getByTestId('command-save').click();
	await expect(page.locator(`[data-testid="command-row"][data-name="${name}"]`)).toBeVisible();

	await page.getByTestId('command-new').click();
	await editor.getByLabel('Name').fill(scoped);
	await editor.getByLabel('Shows in the chats of').selectOption(writer.id);
	await editor.getByLabel('Prompt template').fill('Review: {{input}}');
	await page.getByTestId('command-save').click();
	await expect(page.locator(`[data-testid="command-row"][data-name="${scoped}"]`)).toContainText(
		`Writer ${stamp}`
	);

	// In the writer's chat both show; choosing one from the menu inserts it, Enter sends the expanded template.
	await page.goto(`/agents/${writer.id}/threads/new`);
	const box = page.getByTestId('composer').locator('textarea');
	await box.fill('/');
	await box.pressSequentially(name.slice(0, 9));
	const menu = page.getByTestId('composer-menu');
	await expect(menu.getByRole('option', { name: new RegExp(`/${name}`) })).toBeVisible();
	await menu.getByRole('option', { name: new RegExp(`/${name}`) }).click();
	await expect(box).toHaveValue(`/${name} `);
	await box.pressSequentially('the quarterly notes');
	await box.press('Enter');
	await expect(page.getByTestId('user-message').first()).toContainText(
		`Summarize for Writer ${stamp}:`
	);
	await expect(page.getByTestId('user-message').first()).toContainText('the quarterly notes');
	await expect(page.getByText('Here is the summary.')).toBeVisible();

	await box.fill(`/${scoped.slice(0, 6)}`);
	await expect(menu.getByRole('option', { name: new RegExp(`/${scoped}`) })).toBeVisible();

	// Another agent's chat lists the global command but not the writer's own.
	await page.goto(`/agents/${other.id}/threads/new`);
	await box.fill(`/${scoped.slice(0, 6)}`);
	await expect(page.getByTestId('composer-menu')).toHaveCount(0);
	await box.fill(`/${name.slice(0, 9)}`);
	await expect(menu.getByRole('option', { name: new RegExp(`/${name}`) })).toBeVisible();
});

test('secrets: create with show/hide, rotate, and a used secret shows where it is used', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/settings/secrets');
	const stamp = Date.now();
	const used = `Deploy key ${stamp}`;
	const spare = `Spare key ${stamp}`;
	const value = `sk-e2e-${stamp}-abcd`;

	await page.getByTestId('secret-new').click();
	const editor = page.getByTestId('secret-editor');
	await editor.getByLabel('Name').fill(used);
	await editor.getByLabel('Value', { exact: true }).fill(value);
	await expect(editor.getByLabel('Value', { exact: true })).toHaveAttribute('type', 'password');
	await page.getByTestId('secret-reveal').click();
	await expect(editor.getByLabel('Value', { exact: true })).toHaveAttribute('type', 'text');
	await page.getByTestId('secret-save').click();
	const row = page.locator(`[data-testid="secret-row"][data-name="${used}"]`);
	await expect(row.getByTestId('secret-hint')).toHaveText('••••abcd');
	await expect(row).toContainText('Not used anywhere');
	await expect(page.getByText(value)).toHaveCount(0);

	// A sandbox template uses it by ID.
	const secrets = (await (await page.request.get('/api/secrets', { headers })).json()) as {
		id: string;
		name: string;
	}[];
	const id = secrets.find((s) => s.name === used)?.id;
	expect(id).toBeTruthy();
	const template = await page.request.post('/api/sandbox-templates', {
		headers,
		data: { name: `Deploy ${stamp}`, secretEnvVars: { DEPLOY_KEY: { secretId: id } } }
	});
	expect(template.status()).toBe(201);
	await page.reload();
	await expect(row.getByTestId('secret-usage')).toHaveText(/Sandbox template\s*Deploy/);

	await row.getByTestId('secret-menu').click();
	await page.getByRole('menuitem', { name: 'Rotate value' }).click();
	await editor.getByLabel('New value').fill(`sk-rotated-${stamp}-wxyz`);
	await page.getByTestId('secret-save').click();
	await expect(row.getByTestId('secret-hint')).toHaveText('••••wxyz');

	await row.getByTestId('secret-menu').click();
	await page.getByRole('menuitem', { name: 'Delete' }).click();
	const dialog = page.getByTestId('secret-delete-dialog');
	await expect(dialog).toContainText('still in use');
	await expect(dialog.getByTestId('secret-usage')).toHaveText(/Deploy/);
	await expect(page.getByTestId('secret-delete-confirm')).toHaveCount(0);
	await dialog.getByRole('button', { name: 'Close' }).click();

	// An unused secret can go.
	await page.getByTestId('secret-new').click();
	await editor.getByLabel('Name').fill(spare);
	await editor.getByLabel('Value', { exact: true }).fill('short');
	await page.getByTestId('secret-save').click();
	const spareRow = page.locator(`[data-testid="secret-row"][data-name="${spare}"]`);
	await expect(spareRow.getByTestId('secret-hint')).toHaveText('••••');
	await spareRow.getByTestId('secret-menu').click();
	await page.getByRole('menuitem', { name: 'Delete' }).click();
	await page.getByTestId('secret-delete-confirm').click();
	await expect(spareRow).toHaveCount(0);

	await page.setViewportSize({ width: 390, height: 844 });
	await page.screenshot({ path: test.info().outputPath('secrets-390.png'), fullPage: true });
});

test('backup: create, download after entering the password again, and schedule', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/settings/backup');

	await page.getByTestId('backup-create').click();
	await expect(page.getByTestId('backup-warning')).toContainText('cannot be read');
	await page.getByLabel('Passphrase (optional)').fill('short');
	await page.getByLabel('Repeat the passphrase').fill('short');
	await expect(page.getByText('Use at least 8 characters.')).toBeVisible();
	await expect(page.getByTestId('backup-create-submit')).toBeDisabled();
	await page.getByLabel('Passphrase (optional)').fill('e2e backup passphrase');
	await page.getByLabel('Repeat the passphrase').fill('e2e backup passphrase');
	await expect(page.getByTestId('backup-warning')).toContainText('Keep the passphrase safe');
	await page.getByTestId('backup-create-submit').click();

	const row = page.getByTestId('backup-row').first();
	await expect(row).toHaveAttribute('data-status', 'Completed', { timeout: 20_000 });
	await expect(row).toContainText('Encrypted');

	// The first download asks for the password; after it, the file is saved.
	await row.getByTestId('backup-download').click();
	const reauth = page.getByTestId('reauth-dialog');
	await expect(reauth).toBeVisible();
	await reauth.getByLabel('Password').fill('not my password');
	await page.getByTestId('reauth-submit').click();
	await expect(reauth.getByText('The password is wrong.')).toBeVisible();
	await reauth.getByLabel('Password').fill(owner.password);
	const downloaded = page.waitForEvent('download');
	await page.getByTestId('reauth-submit').click();
	expect((await downloaded).suggestedFilename()).toMatch(/^otomo-.*\.tar\.gz\.enc$/);
	await expect(reauth).toHaveCount(0);

	// Daily backups.
	await page.getByTestId('backup-schedule-enabled').check();
	await page.getByLabel('Time').fill('04:30');
	await page.getByLabel('Keep the last').fill('3');
	await page.getByTestId('backup-schedule-save').click();
	await expect(page.getByText('Backup schedule saved.')).toBeVisible();
	await page.reload();
	await expect(page.getByTestId('backup-schedule-enabled')).toBeChecked();
	await expect(page.getByLabel('Time')).toHaveValue('04:30');
	await page.getByTestId('backup-schedule-enabled').uncheck();
	await page.getByTestId('backup-schedule-save').click();
	await expect(page.getByText('Backup schedule saved.').first()).toBeVisible();

	await page.setViewportSize({ width: 390, height: 844 });
	await page.screenshot({ path: test.info().outputPath('backup-390.png'), fullPage: true });

	await row.getByTestId('backup-delete').click();
	await page.getByTestId('backup-delete-confirm').click();
	await expect(page.getByTestId('backup-row')).toHaveCount(0);
});

test('configuration: export, then import shows a dry run and recreates what is missing', async ({
	page
}) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/settings/backup');
	const created = await page.request.post('/api/slash-commands', {
		headers,
		data: { name: 'e2e-export', promptTemplate: 'Exported: {{input}}' }
	});
	expect(created.status()).toBe(201);
	const command = (await created.json()) as { id: string };
	const kept = await page.request.post('/api/slash-commands', {
		headers,
		data: { name: 'e2e-kept', promptTemplate: 'Kept: {{input}}' }
	});
	expect(kept.status()).toBe(201);

	const downloaded = page.waitForEvent('download');
	await page.getByTestId('workspace-export').click();
	const download = await downloaded;
	expect(download.suggestedFilename()).toMatch(/^otomo-workspace-\d{8}\.zip$/);
	const file = test.info().outputPath('workspace.zip');
	await download.saveAs(file);

	// Gone here, so the import creates it again; everything else exists and is skipped.
	const removed = await page.request.delete(`/api/slash-commands/${command.id}`, {
		headers: { ...headers, 'If-Match': created.headers()['etag'] }
	});
	expect(removed.status()).toBe(204);

	await page.getByTestId('workspace-import').click();
	const dialog = page.getByTestId('workspace-import-dialog');
	await dialog.getByTestId('workspace-import-file').setInputFiles(file);
	const item = dialog.locator('[data-testid="workspace-import-item"][data-name="e2e-export"]');
	await expect(item).toHaveAttribute('data-action', 'Create');
	await expect(item).toContainText('Create');
	await expect(dialog.getByTestId('workspace-import-summary')).toContainText('Would create 1');
	await expect(
		dialog.locator('[data-testid="workspace-import-item"][data-name="e2e-kept"]')
	).toHaveAttribute('data-action', 'Skip');

	await page.setViewportSize({ width: 390, height: 844 });
	await page.screenshot({ path: test.info().outputPath('import-390.png'), fullPage: true });
	await page.setViewportSize({ width: 1280, height: 900 });

	await dialog.getByTestId('workspace-import-submit').click();
	await expect(dialog.getByTestId('workspace-import-summary')).toContainText('Created 1');
	await expect(item).toContainText('Created');
	const list = await page.request.get('/api/slash-commands', { headers });
	const names = ((await list.json()) as { name: string }[]).map((c) => c.name);
	expect(names).toContain('e2e-export');
});

test('about: versions and the third-party licenses with their texts', async ({ page }) => {
	await page.setViewportSize({ width: 1280, height: 900 });
	await signIn(page, '/settings/about');
	const versions = page.getByTestId('about-versions');
	await expect(versions).toContainText('Version');
	await expect(versions).toContainText('Sqlite');

	await page.getByTestId('license-search').fill('cronos');
	const row = page.locator('[data-testid="license-row"][data-name="Cronos"]');
	await expect(row).toContainText('MIT');
	await expect(page.getByTestId('license-row')).toHaveCount(1);
	await row.getByTestId('license-toggle').click();
	await expect(row.getByTestId('license-text')).toContainText('Permission is hereby granted');

	await page.getByTestId('license-search').fill('');
	await expect(page.locator('[data-testid="license-row"][data-name="svelte"]')).toBeVisible();

	await page.setViewportSize({ width: 390, height: 844 });
	await page.screenshot({ path: test.info().outputPath('about-390.png'), fullPage: false });
});

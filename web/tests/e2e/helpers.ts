import { expect, type APIRequestContext, type Page } from '@playwright/test';

// Shared steps for the chat e2e files. The owner account comes from 01-shell.

export const owner = { email: 'ada@example.com', password: 'analytical engine' };

export async function signIn(page: Page, next: string): Promise<void> {
	await page.goto(`/login?next=${encodeURIComponent(next)}`);
	await page.getByLabel('Email').fill(owner.email);
	await page.getByLabel('Password').fill(owner.password);
	await page.getByRole('button', { name: 'Sign in' }).click();
	await expect(page).toHaveURL(new RegExp(`${next.replace(/[/?]/g, '\\$&')}$`));
}

const headers = { 'X-Otomo-Client': 'web' };

async function json<T>(response: Awaited<ReturnType<APIRequestContext['get']>>): Promise<T> {
	expect(response.ok(), `${response.url()} → ${response.status()} ${await response.text()}`).toBe(
		true
	);
	return (await response.json()) as T;
}

/** The test-only Fake provider (spec 04 §10); its models are the scripts in tests/e2e/scripts. */
export async function fakeConnection(request: APIRequestContext): Promise<string> {
	const existing = await json<{ id: string; kind: string }[]>(
		await request.get('/api/providers', { headers })
	);
	const found = existing.find((c) => c.kind === 'Fake');
	if (found) return found.id;
	const created = await json<{ id: string }>(
		await request.post('/api/providers', { headers, data: { name: 'Scripted', kind: 'Fake' } })
	);
	return created.id;
}

/**
 * An agent whose model is the scripted model `script` (a file in tests/e2e/scripts). Its approval mode is `Never`
 * unless `approvals` is set, so files that are not about approvals (spec 15) run their tools without asking.
 */
export async function scriptedAgent(
	request: APIRequestContext,
	name: string,
	script: string,
	options: {
		approvals?: boolean;
		builtins?: string[];
		sandbox?: boolean;
		/** Turns on the sandbox and the browser in this mode (spec 10). */
		browser?: 'Headless' | 'Headful';
		/** Gives the workspace-control tools (spec 17). */
		workspaceControl?: boolean;
		/** Lets it delegate to any agent (spec 17). */
		delegation?: boolean;
		/** Turns on inline interactive UI (spec 27). */
		ui?: boolean;
	} = {}
): Promise<{ id: string; slug: string }> {
	const connectionId = await fakeConnection(request);
	return json<{ id: string; slug: string }>(
		await request.post('/api/agents', {
			headers,
			data: {
				name,
				config: {
					instructions: 'You are a test agent.',
					model: { primary: { connectionId, modelId: script } },
					tools: { enabledBuiltins: options.builtins ?? ['ask_user', 'update_plan', 'web_fetch'] },
					approval: { mode: options.approvals ? 'Ask' : 'Never' },
					...(options.sandbox || options.browser ? { sandbox: { enabled: true } } : {}),
					...(options.browser ? { browser: { mode: options.browser } } : {}),
					...(options.workspaceControl ? { workspaceControl: { enabled: true } } : {}),
					...(options.delegation ? { delegation: { enabled: true } } : {}),
					...(options.ui ? { ui: { inline: true } } : {})
				}
			}
		})
	);
}

/** The server's default `layout` (spec 23 §4.5, version 2). */
export function defaultLayout(): Record<string, unknown> {
	return {
		version: 2,
		rail: { agentIds: [], expanded: false, shortcuts: ['inbox', 'library'] },
		room: { showResting: false, board: true },
		home: {
			widgets: [
				{ id: 'jobs', type: 'upcomingJobs', size: 'md' },
				{ id: 'artifacts', type: 'pinnedArtifacts', size: 'md' },
				{ id: 'usage', type: 'usage', size: 'sm' }
			]
		}
	};
}

type LayoutDoc = Record<string, unknown> & {
	rail: Record<string, unknown>;
	room: Record<string, unknown>;
	home: { widgets: Record<string, unknown>[] };
};

/** Changes the owner's `layout` preference through the API (tests that need a widget or the expanded rail). */
export async function changeLayout(
	request: APIRequestContext,
	mutate: (layout: LayoutDoc) => Record<string, unknown>
): Promise<void> {
	const current = await request.get('/api/preferences/layout', { headers });
	expect(current.ok()).toBe(true);
	const { value } = (await current.json()) as { value: LayoutDoc };
	const saved = await request.put('/api/preferences/layout', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: mutate(value)
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

/** Puts the `layout` preference back to the server's default. */
export function resetLayout(request: APIRequestContext): Promise<void> {
	return changeLayout(request, () => defaultLayout());
}

/**
 * Puts the "Running now" and "Inbox" widgets first on the board (they are not on the default board of spec 23, but the
 * overview tests of spec 17 and 19 read them).
 */
export function withRunningNow(request: APIRequestContext): Promise<void> {
	return changeLayout(request, (layout) => ({
		...layout,
		home: {
			widgets: [
				{ id: 'running', type: 'runningNow', size: 'md' },
				{ id: 'inbox', type: 'inbox', size: 'sm' },
				...layout.home.widgets.filter((w) => w.type !== 'runningNow' && w.type !== 'inbox')
			]
		}
	}));
}

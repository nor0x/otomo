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
					...(options.delegation ? { delegation: { enabled: true } } : {})
				}
			}
		})
	);
}

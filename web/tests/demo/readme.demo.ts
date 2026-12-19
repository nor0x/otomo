import { createServer, type Server } from 'node:http';
import { expect, test, type APIRequestContext } from '@playwright/test';

// The readme's screenshot of the room (docs/images/room.png): a fresh workspace with six agents whose scripted models
// (tests/demo/scripts) leave one asking for approval, one asking a question, two at work and two done, plus jobs and
// a pinned chart on the board. Run with `npm --prefix web run screenshots`.

const headers = { 'X-Otomo-Client': 'web' };
const owner = { displayName: 'Sam', email: 'sam@example.com', password: 'demo workspace only' };
const output = new URL('../../../docs/images/room.png', import.meta.url).pathname;

/** The endpoints the working agents fetch from (see the scripts): they accept and never answer. */
const stalledPorts = [3000, 8888];

interface Agent {
	id: string;
}

async function ok<T>(response: Awaited<ReturnType<APIRequestContext['get']>>): Promise<T> {
	expect(response.ok(), `${response.url()} → ${response.status()} ${await response.text()}`).toBe(
		true
	);
	return (await response.json()) as T;
}

async function agent(
	request: APIRequestContext,
	connectionId: string,
	name: string,
	description: string,
	script: string,
	options: { approvals?: boolean; sandbox?: boolean; builtins?: string[] } = {}
): Promise<Agent> {
	return ok<Agent>(
		await request.post('/api/agents', {
			headers,
			data: {
				name,
				description,
				appearance: { avatarSeed: `${name.toLowerCase()}-demo` },
				config: {
					instructions: description,
					model: { primary: { connectionId, modelId: script } },
					tools: {
						enabledBuiltins: [
							'ask_user',
							'update_plan',
							'web_fetch',
							'publish_artifact',
							...(options.builtins ?? [])
						]
					},
					approval: { mode: options.approvals ? 'Ask' : 'Never' },
					...(options.sandbox ? { sandbox: { enabled: true } } : {})
				}
			}
		})
	);
}

async function send(request: APIRequestContext, to: Agent, text: string): Promise<void> {
	await ok(
		await request.post(`/api/agents/${to.id}/submissions`, {
			headers,
			data: { requestId: `demo-${to.id}`, text, attachments: [] }
		})
	);
}

async function job(
	request: APIRequestContext,
	of: Agent,
	name: string,
	prompt: string,
	cron: string
): Promise<void> {
	const created = await ok<{ id: string }>(
		await request.post('/api/jobs', {
			headers,
			data: {
				agentId: of.id,
				name,
				promptTemplate: prompt,
				threadPolicy: 'NewThreadPerRun',
				concurrencyPolicy: 'Skip',
				maxAttempts: 1,
				timeoutMinutes: 30,
				enabled: true
			}
		})
	);
	await ok(
		await request.post(`/api/jobs/${created.id}/triggers`, {
			headers,
			data: { kind: 'Cron', cronExpression: cron, timeZone: 'Europe/Vienna' }
		})
	);
}

/** Pins the artifact with this title once its agent has published it. */
async function pin(request: APIRequestContext, title: string): Promise<void> {
	const find = async () => {
		const list = await ok<{ items: { id: string; title: string }[] }>(
			await request.get('/api/artifacts', { headers })
		);
		return list.items.find((a) => a.title === title)?.id ?? null;
	};
	await expect.poll(find).not.toBeNull();
	const id = (await find())!;
	const current = await request.get(`/api/artifacts/${id}`, { headers });
	const etag = current.headers()['etag'];
	await ok(
		await request.patch(`/api/artifacts/${id}`, {
			headers: { ...headers, ...(etag ? { 'If-Match': etag } : {}) },
			data: { pinned: true }
		})
	);
}

function stall(port: number, host: string): Promise<Server> {
	const server = createServer(() => {});
	return new Promise((resolve, reject) => {
		server.once('error', reject);
		server.listen(port, host, () => resolve(server));
	});
}

test.use({ colorScheme: 'dark', viewport: { width: 1440, height: 1120 }, deviceScaleFactor: 2 });

test('readme: the room with a demo crew', async ({ page }) => {
	test.setTimeout(120_000);
	const servers = await Promise.all(
		stalledPorts.flatMap((port) => [stall(port, '127.0.0.1'), stall(port, '::1')])
	);
	try {
		const request = page.request;
		// Setup signs the owner in: the page shares the request's cookies.
		await ok(await request.post('/api/setup', { headers, data: owner }));

		const { id: connectionId } = await ok<{ id: string }>(
			await request.post('/api/providers', { headers, data: { name: 'Demo', kind: 'Fake' } })
		);

		// In the rail's order: who needs you first, then who works, then who is around.
		const mira = await agent(
			request,
			connectionId,
			'Mira',
			'Release engineer: ships to staging and production, watches the rollout.',
			'demo-release',
			{ approvals: true, sandbox: true, builtins: ['shell'] }
		);
		const juno = await agent(
			request,
			connectionId,
			'Juno',
			'Support: answers the help desk inbox in our voice and escalates the hard cases.',
			'demo-support'
		);
		const rhea = await agent(
			request,
			connectionId,
			'Rhea',
			'On call: watches dashboards and alerts, and writes the incident notes.',
			'demo-oncall'
		);
		const theo = await agent(
			request,
			connectionId,
			'Theo',
			'Research: market and competitor research with sources.',
			'demo-research'
		);
		const kai = await agent(
			request,
			connectionId,
			'Kai',
			'Analytics: weekly metrics, charts and the numbers behind them.',
			'demo-analytics'
		);
		const nora = await agent(
			request,
			connectionId,
			'Nora',
			'Writing: release notes, changelogs and the blog.',
			'demo-writer'
		);

		await send(request, kai, 'How did signups do this week?');
		await send(request, nora, 'Write the release notes for v2.14.');
		await send(request, mira, 'Ship v2.14.0 once staging is green.');
		await send(request, juno, 'Go through the new support tickets.');
		await send(request, rhea, 'Why did checkout get slow this afternoon?');
		await send(request, theo, 'Compare the pricing of note-taking apps with AI features.');

		await job(
			request,
			rhea,
			'Nightly uptime check',
			'Check uptime and error rates of the last 24 hours.',
			'0 2 * * *'
		);
		await job(
			request,
			kai,
			'Monday metrics',
			'Publish last week’s signups, churn and revenue.',
			'0 8 * * 1'
		);
		await job(request, juno, 'Inbox sweep', 'Answer the new support tickets.', '0 9 * * 1-5');

		// Kai's chart and Nora's release notes go on the board, which shows jobs and pinned artifacts only.
		for (const title of ['Weekly signups', 'Release notes v2.14']) await pin(request, title);
		const layout = await request.get('/api/preferences/layout', { headers });
		const { value } = await ok<{ value: { home: Record<string, unknown> } }>(layout);
		await ok(
			await request.put('/api/preferences/layout', {
				headers: { ...headers, 'If-Match': layout.headers()['etag'] },
				data: {
					...value,
					home: {
						...value.home,
						widgets: [
							{ id: 'jobs', type: 'upcomingJobs', size: 'md' },
							{ id: 'artifacts', type: 'pinnedArtifacts', size: 'md' }
						]
					}
				}
			})
		);

		await page.goto('/');
		const needs = page.locator('[data-testid="room-group"][data-group="needs"]');
		await expect(needs).toContainText('Mira', { timeout: 30_000 });
		await expect(needs).toContainText('Juno');
		const working = page.locator('[data-testid="room-group"][data-group="working"]');
		await expect(working).toContainText('localhost:3000');
		await expect(working).toContainText('localhost:8888');
		await expect(page.getByText('Weekly signups')).toBeVisible();
		await expect(page.getByText('Release notes v2.14')).toBeVisible();
		await page.evaluate(() => document.fonts.ready);
		// Let the faces settle and the elapsed time pass a few seconds.
		await page.waitForTimeout(4000);
		await page.screenshot({ path: output });
	} finally {
		for (const server of servers) {
			server.closeAllConnections();
			server.close();
		}
	}
});

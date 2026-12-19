import { afterEach, describe, expect, it, vi } from 'vitest';
import { page, type Locator } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { builtInBlocks } from './blocks.ts';
import { screenBudget } from './blocks/screen-budget.svelte.ts';
import Host from './testing/block-host.test.svelte';
import { ada, base1, homeData, kai, thread1 } from './testing/fixtures.ts';

// Spec 26 HD-06: each built-in block renders from home data with its options; a missing reference shows the
// "not found" note instead of failing.

const catalog = [
	'room',
	'board',
	'agents',
	'agent',
	'agent-avatar',
	'greeting',
	'composer',
	'quick-prompt',
	'prompts',
	'thread',
	'threads',
	'screen',
	'delegations',
	'knowledge-base',
	'inbox',
	'running-now',
	'upcoming-jobs',
	'job-status',
	'usage',
	'pinned-artifacts',
	'artifact',
	'markdown',
	'clock',
	'image',
	'link'
];

const note = () => page.getByTestId('home-block-note');

/** The text of the element a locator finds, or '' while there is none (`toHaveTextContent` matches whole texts only). */
const textOf = (locator: Locator) => locator.query()?.textContent ?? '';

describe('home blocks', () => {
	afterEach(() => vi.unstubAllGlobals());

	it('cover the catalog', () => {
		expect(Object.keys(builtInBlocks).sort()).toEqual([...catalog].sort());
	});

	it('agents: a grid of all agents, or only some, or one group', async () => {
		const screen = await render(Host, { type: 'agents', options: { show: ['activity', 'stats'] } });
		await expect.element(page.getByTestId('home-agents')).toHaveAttribute('data-view', 'grid');
		await expect
			.poll(() => screen.container.querySelectorAll('[data-testid="home-agents-item"]').length)
			.toBe(2);
		await expect.element(page.getByText('Reading papers')).toBeVisible();
		await expect
			.poll(() => textOf(page.getByTestId('home-agents-stats').first()))
			.toMatch(/2 threads/);
		await screen.unmount();

		const working = await render(Host, {
			type: 'agents',
			options: { group: 'working', view: 'list' }
		});
		await expect
			.poll(() => working.container.querySelectorAll('[data-testid="home-agents-item"]').length)
			.toBe(1);
		expect(working.container.querySelector('[data-agent]')!.getAttribute('data-agent')).toBe(ada);
		await working.unmount();

		const some = await render(Host, { type: 'agents', options: { agents: ['@kai'], view: 'row' } });
		await expect
			.poll(() => some.container.querySelector('[data-agent]')?.getAttribute('data-agent'))
			.toBe(kai);
	});

	it('agent: one agent with its status and actions', async () => {
		await render(Host, {
			type: 'agent',
			options: { agent: '@ada', actions: ['chat', 'computer'] }
		});
		await expect.element(page.getByTestId('home-agent')).toHaveAttribute('data-status', 'Running');
		await expect
			.element(page.getByRole('link', { name: 'Chat' }))
			.toHaveAttribute('href', `/agents/${ada}/threads/new`);
		await expect
			.element(page.getByRole('link', { name: 'Computer' }))
			.toHaveAttribute('href', `/agents/${ada}/computer`);
	});

	it('agent and agent-avatar: a missing agent is "not found"', async () => {
		const screen = await render(Host, { type: 'agent', options: { agent: '@nobody' } });
		await expect.poll(() => textOf(note())).toMatch(/There is no agent “@nobody”\./);
		await screen.unmount();
		await render(Host, { type: 'agent-avatar', options: { agent: '@nobody' } });
		await expect.element(note()).toHaveAttribute('data-kind', 'notFound');
	});

	it('agent-avatar: the avatar alone, linking to the agent', async () => {
		await render(Host, { type: 'agent-avatar', options: { agent: kai, size: 128 } });
		await expect
			.element(page.getByTestId('home-agent-avatar'))
			.toHaveAttribute('href', `/agents/${kai}`);
		await expect.element(page.getByRole('img', { name: 'Kai' })).toBeVisible();
	});

	it('greeting: the greeting with the user name and the date', async () => {
		await render(Host, { type: 'greeting' });
		await expect.poll(() => textOf(page.getByTestId('home-greeting'))).toMatch(/Good evening, Sam/);
		await expect.poll(() => textOf(page.getByTestId('home-greeting'))).toMatch(/2026/);
	});

	it('clock: the time, in another zone when asked', async () => {
		await render(Host, { type: 'clock', options: { format: 'HH:mm:ss', timeZone: 'Asia/Tokyo' } });
		await expect.poll(() => textOf(page.getByTestId('home-clock'))).toMatch(/\d\d:\d\d:\d\d/);
		await expect.element(page.getByText('Asia/Tokyo')).toBeVisible();
	});

	it('composer: the crew composer, or "not found" for an unknown agent', async () => {
		await render(Host, { type: 'composer', options: { agent: '@nobody' } });
		await expect.element(page.getByTestId('home-composer')).toBeInTheDocument();
		await expect.element(note()).toHaveAttribute('data-kind', 'notFound');
	});

	it('quick-prompt: needs a known agent', async () => {
		await render(Host, { type: 'quick-prompt', options: { agent: '@nobody' } });
		await expect.element(note()).toHaveAttribute('data-kind', 'notFound');
	});

	it('prompts: buttons for the chosen slash commands', async () => {
		await render(Host, { type: 'prompts', options: { prompts: ['review'] } });
		await expect.element(page.getByRole('button', { name: 'review' })).toBeVisible();
		await expect.element(page.getByRole('button', { name: 'summarize' })).not.toBeInTheDocument();
	});

	it('thread: the latest thread of an agent with its state and an Open link', async () => {
		await render(Host, { type: 'thread', options: { agent: '@kai', latest: true } });
		await expect
			.element(page.getByTestId('home-thread-view'))
			.toHaveAttribute('data-state', 'waiting');
		await expect
			.element(page.getByRole('link', { name: 'Open' }))
			.toHaveAttribute('href', `/agents/${kai}/threads/${thread1}`);
	});

	it('threads: a list, or kanban columns by state', async () => {
		const list = await render(Host, { type: 'threads', options: { limit: 1 } });
		await expect
			.poll(() => list.container.querySelectorAll('[data-testid="home-thread"]').length)
			.toBe(1);
		await list.unmount();
		const kanban = await render(Host, { type: 'threads', options: { view: 'kanban' } });
		await expect
			.poll(() =>
				kanban.container.querySelector('[data-column="waiting"] [data-testid="home-thread"]')
			)
			.toBeTruthy();
		expect(
			kanban.container.querySelector('[data-column="running"] [data-testid="home-thread"]')
		).toBeTruthy();
		expect(
			kanban.container.querySelector('[data-column="failed"] [data-testid="home-thread"]')
		).toBeNull();
	});

	it('screen: an asleep computer says so, a computerless agent has no screen', async () => {
		const asleep = await render(Host, { type: 'screen', options: { agent: '@ada' } });
		await expect.element(page.getByTestId('home-screen')).toHaveAttribute('data-screen', 'asleep');
		await expect.element(page.getByText('Asleep')).toBeVisible();
		await asleep.unmount();
		await render(Host, { type: 'screen', options: { agent: '@kai' } });
		await expect.element(page.getByText('No screen')).toBeVisible();
	});

	it('screen: a fifth live screen falls back to snapshots', async () => {
		class OpenSocket {
			binaryType = 'blob';
			onmessage: unknown = null;
			onclose: unknown = null;
			close() {}
		}
		vi.stubGlobal('WebSocket', OpenSocket);
		vi.stubGlobal(
			'fetch',
			vi.fn(() => Promise.resolve(new Response(null, { status: 404 })))
		);
		const data = homeData();
		data.agents![0].screen = 'live';
		const screens = [];
		for (let i = 0; i < 5; i++)
			screens.push(await render(Host, { type: 'screen', options: { agent: '@ada' }, data }));
		await expect
			.poll(() => document.querySelectorAll('[data-testid="home-screen"][data-mode="live"]').length)
			.toBe(4);
		expect(
			document.querySelectorAll('[data-testid="home-screen"][data-mode="snapshot"]')
		).toHaveLength(1);
		expect(screenBudget.holders).toHaveLength(4);
		await screens[0].unmount();
		await expect
			.poll(() => document.querySelectorAll('[data-testid="home-screen"][data-mode="live"]').length)
			.toBe(4);
		for (const screen of screens.slice(1)) await screen.unmount();
		expect(screenBudget.holders).toHaveLength(0);
	});

	it('delegations: active ones as a graph, the last day as a list', async () => {
		const graph = await render(Host, { type: 'delegations' });
		await expect
			.element(page.getByTestId('home-delegations'))
			.toHaveAttribute('data-layout', 'graph');
		expect(graph.container.querySelectorAll('[data-testid="home-delegation"]')).toHaveLength(1);
		await graph.unmount();
		const list = await render(Host, {
			type: 'delegations',
			options: { scope: '24h', layout: 'list' }
		});
		await expect
			.poll(() => list.container.querySelectorAll('[data-testid="home-delegation"]').length)
			.toBe(2);
		await expect.element(page.getByText('Write the parser')).toBeVisible();
	});

	it('knowledge-base: stats and a search box, by ID or name', async () => {
		await render(Host, { type: 'knowledge-base', options: { base: 'Handbook' } });
		await expect
			.poll(() => textOf(page.getByTestId('home-knowledge-base')))
			.toMatch(/42 documents/);
		await expect
			.element(page.getByRole('link', { name: 'Handbook' }))
			.toHaveAttribute('href', `/knowledge/${base1}`);
		await expect
			.element(
				page.getByRole('searchbox').or(page.getByLabelText('Search this knowledge base').first())
			)
			.toBeVisible();
	});

	it('the spec 20 widgets render as blocks', async () => {
		const inbox = await render(Host, { type: 'inbox' });
		await expect.element(page.getByTestId('inbox-summary')).toHaveAttribute('data-count', '3');
		await inbox.unmount();
		const markdown = await render(Host, {
			type: 'markdown',
			options: { content: '**Hello** board' }
		});
		await expect.element(page.getByText('Hello')).toBeVisible();
		await markdown.unmount();
		await render(Host, { type: 'artifact' });
		await expect.poll(() => textOf(note())).toMatch(/missing a required option/);
	});

	it('image: a pack asset by its asset: path', async () => {
		const pixel = 'data:image/gif;base64,R0lGODlhAQABAAAAACw=';
		const missing = await render(Host, {
			type: 'image',
			options: { src: 'asset:assets/none.png' }
		});
		await expect.element(note()).toHaveAttribute('data-kind', 'notFound');
		await missing.unmount();
		vi.stubGlobal('fetch', vi.fn());
		await render(Host, {
			type: 'image',
			options: { src: 'asset:assets/a.gif', alt: 'Logo', fit: 'cover' },
			assets: { 'assets/a.gif': pixel }
		});
		await expect.element(page.getByRole('img', { name: 'Logo' })).toHaveAttribute('src', pixel);
	});

	it('link: named routes only', async () => {
		const ok = await render(Host, {
			type: 'link',
			options: { to: 'agent.chat', agent: '@ada', label: 'Talk to Ada', icon: 'chat' }
		});
		await expect
			.element(page.getByRole('link', { name: 'Talk to Ada' }))
			.toHaveAttribute('href', `/agents/${ada}/threads/new`);
		await ok.unmount();
		await render(Host, { type: 'link', options: { to: 'javascript:alert(1)' } });
		await expect.poll(() => textOf(note())).toMatch(/does not lead anywhere/);
	});
});

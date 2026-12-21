import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { flushSync } from 'svelte';
import AgentAvatar from './agent-avatar.svelte';
import AvatarRow from './avatar-row.test.svelte';
import { Avatomo } from './avatomo.ts';
import { idSeed } from './seeds.ts';
import { liveBudget } from './live-budget.svelte.ts';

describe('AgentAvatar', () => {
	it('renders a living avatar from 40 px whose svg stays hidden after every rebuild', async () => {
		const screen = await render(AgentAvatar, { seed: 'ada', size: 48 });
		const host = screen.container.querySelector<HTMLElement>('[data-avatar="live"]')!;
		expect(host).not.toBeNull();
		expect(host.getAttribute('aria-hidden')).toBe('true');
		const first = host.querySelector('svg')!;
		expect(first.getAttribute('aria-hidden')).toBe('true');
		expect(first.hasAttribute('aria-label')).toBe(false);

		await screen.rerender({ seed: 'bob', size: 48 });
		flushSync();
		const rebuilt = host.querySelector('svg')!;
		expect(rebuilt).not.toBe(first);
		expect(host.dataset.seed).toBe('bob');
		expect(rebuilt.getAttribute('aria-hidden')).toBe('true');
		expect(rebuilt.hasAttribute('aria-label')).toBe(false);
	});

	it('renders a static data: image below 40 px, decorative unless labelled', async () => {
		const screen = await render(AgentAvatar, { seed: 'ada', size: 28 });
		const img = screen.container.querySelector('img')!;
		expect(img.dataset.avatar).toBe('static');
		expect(img.getAttribute('src')).toBe(Avatomo.toDataURI('ada', { mood: 'neutral' }));
		expect(img.getAttribute('alt')).toBe('');

		await screen.rerender({ seed: 'ada', size: 28, label: 'Ada, idle' });
		expect(img.getAttribute('alt')).toBe('Ada, idle');
	});

	it('draws the look it is given, static and living', async () => {
		const screen = await render(AgentAvatar, { seed: 'ada', size: 28, look: 'mono' });
		const img = screen.container.querySelector('img')!;
		expect(img.dataset.look).toBe('mono');
		expect(img.getAttribute('src')).toContain('mask');

		const living = await render(AgentAvatar, { seed: 'ada', size: 48, look: 'outline' });
		const host = living.container.querySelector<HTMLElement>('[data-avatar="live"]')!;
		expect(host.dataset.look).toBe('outline');
		const first = host.querySelector('svg')!;
		await living.rerender({ seed: 'ada', size: 48, look: 'flat' });
		flushSync();
		const rebuilt = host.querySelector('svg')!;
		expect(rebuilt).not.toBe(first);
		expect(rebuilt.getAttribute('aria-hidden')).toBe('true');
		expect(host.dataset.look).toBe('flat');
	});

	it('names a labelled living avatar as an image', async () => {
		const screen = await render(AgentAvatar, { seed: 'ada', size: 56, label: 'Ada, running' });
		const host = screen.container.querySelector<HTMLElement>('[data-avatar="live"]')!;
		expect(host.getAttribute('role')).toBe('img');
		expect(host.getAttribute('aria-label')).toBe('Ada, running');
		expect(host.hasAttribute('aria-hidden')).toBe(false);
		expect(host.querySelector('svg')!.getAttribute('aria-hidden')).toBe('true');
	});

	it('draws the agent ID’s face for an invalid seed', async () => {
		const agentId = '0190d1c2-e3f4-7a5b-8c7d-8e9f0a1b2c3d';
		const screen = await render(AgentAvatar, { seed: 'bad seed <x>', agentId, size: 24 });
		const img = screen.container.querySelector('img')!;
		expect(img.dataset.seed).toBe(idSeed(agentId));
		expect(img.getAttribute('src')).toBe(Avatomo.toDataURI(idSeed(agentId), { mood: 'neutral' }));
	});

	it('passes interactive to avatomo explicitly', async () => {
		const create = vi.spyOn(Avatomo, 'create');
		try {
			await render(AgentAvatar, { seed: 'ada', size: 48 });
			await render(AgentAvatar, { seed: 'bob', size: 48, interactive: true });
			// avatomo's own default is true, so otomo never leaves it out.
			expect(create.mock.calls.map(([, options]) => options?.interactive)).toEqual([false, true]);
		} finally {
			create.mockRestore();
		}
	});

	it('falls back to static avatars past the live budget of 40', async () => {
		expect(liveBudget.used).toBe(0);
		const screen = await render(AvatarRow, { count: 45, size: 48 });
		await expect
			.poll(() => screen.container.querySelectorAll('[data-avatar="live"]').length)
			.toBe(40);
		expect(screen.container.querySelectorAll('[data-avatar="static"]')).toHaveLength(5);
		expect(liveBudget.used).toBe(40);

		// Freed places go to waiting avatars.
		await screen.rerender({ count: 45, size: 48, staticFirst: 3 });
		await expect
			.poll(() => screen.container.querySelectorAll('[data-avatar="live"]').length)
			.toBe(40);
		await screen.unmount();
		expect(liveBudget.used).toBe(0);
	});

	it("takes the places of the rail's avatars for the page's when the budget is full", async () => {
		expect(liveBudget.used).toBe(0);
		const screen = await render(AvatarRow, { count: 45, size: 48, yieldsLive: true, page: 2 });
		const page = screen.container.querySelector('[data-testid="page"]')!;
		await expect.poll(() => page.querySelectorAll('[data-avatar="live"]').length).toBe(2);
		await expect
			.poll(() => screen.container.querySelectorAll('[data-avatar="live"]').length)
			.toBe(40);

		// The page's avatars leave: the rail's get their places back.
		await screen.rerender({ count: 45, size: 48, yieldsLive: true, page: 0 });
		await expect
			.poll(() => screen.container.querySelectorAll('[data-avatar="live"]').length)
			.toBe(40);
		await screen.unmount();
		expect(liveBudget.used).toBe(0);
	});
});

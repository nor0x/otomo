import { describe, expect, it } from 'vitest';
import { page, type Locator } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { HomeDataClient } from '#lib/home/data.svelte.ts';
import Host from './testing/template-host.test.svelte';
import { ada } from './testing/fixtures.ts';

// Spec 26 HD-07: a template renders with home data, its output is sanitized, links lead to routes or ask first,
// blocks mount inside it and keep their state when the data changes.

const textOf = (locator: Locator) => locator.query()?.textContent ?? '';

describe('home template', () => {
	it('renders home data and options, without script', async () => {
		await render(Host, {
			source:
				'<h1 class="hud">{{ user.greeting }}, {{ user.name }}</h1><p>{{ options.title }}</p>' +
				'{% for agent in agents %}<span class="slot" onclick="alert(1)">{{ agent.name }}</span>{% endfor %}' +
				'<script>window.pwned = 1</script><a href="javascript:alert(1)">x</a>',
			options: { title: 'Party' }
		});
		await expect.poll(() => textOf(page.getByRole('heading'))).toBe('Good evening, Sam');
		await expect.element(page.getByText('Party')).toBeVisible();
		const html = page.getByTestId('home-template').query()!.innerHTML;
		expect(html).not.toMatch(/script|onclick|javascript/);
		expect((window as { pwned?: number }).pwned).toBeUndefined();
	});

	it('mounts blocks and turns links into routes; external links ask first', async () => {
		await render(Host, {
			source:
				'<otomo-block type="agent" agent="@ada" actions="chat, profile" frame="none"></otomo-block>' +
				'<otomo-link to="inbox">Inbox</otomo-link><otomo-link href="https://example.com/docs">Docs</otomo-link>'
		});
		await expect.element(page.getByTestId('home-agent')).toHaveAttribute('data-agent', ada);
		await expect.element(page.getByRole('link', { name: 'Profile' })).toBeVisible();
		await expect
			.element(page.getByRole('link', { name: 'Inbox' }))
			.toHaveAttribute('href', '/inbox');
		await page.getByRole('link', { name: 'Docs' }).click();
		await expect
			.poll(() => textOf(page.getByTestId('template-external')))
			.toBe('https://example.com/docs');
	});

	it('keeps a block and its state when the data changes', async () => {
		let home: HomeDataClient | undefined;
		await render(Host, {
			source:
				'<p data-testid="count">{{ agents.size }} agents, first {{ agents.first.name }}</p>' +
				'<otomo-block type="knowledge-base" base="Handbook"></otomo-block>',
			onready: (client: HomeDataClient) => (home = client)
		});
		await expect.poll(() => textOf(page.getByTestId('count'))).toBe('2 agents, first Ada');
		const search = page.getByRole('textbox', { name: 'Search this knowledge base' });
		await search.fill('pricing');
		const input = search.query();
		home!.data.agents = [{ ...home!.data.agents![0], name: 'Ada Lovelace' }];
		await expect.poll(() => textOf(page.getByTestId('count'))).toBe('1 agents, first Ada Lovelace');
		expect(search.query()).toBe(input);
		await expect.element(search).toHaveValue('pricing');
	});

	it('reports a template that cannot be shown', async () => {
		await render(Host, { source: '{% include "x" %}' });
		await expect.poll(() => textOf(page.getByTestId('template-error'))).toMatch(/include/);
	});
});

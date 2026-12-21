import { describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import MenuHost from './menu-host.test.svelte';
import '../../../routes/layout.css';

describe('menu', () => {
	it('scrolls when its items are taller than the window, so the last one can be chosen', async () => {
		const onselect = vi.fn();
		await render(MenuHost, { count: 80, onselect });
		await page.getByRole('button', { name: 'Choose' }).click();
		const menu = page.getByRole('menu').element() as HTMLElement;
		expect(menu.getBoundingClientRect().bottom).toBeLessThanOrEqual(window.innerHeight);
		expect(menu.scrollHeight).toBeGreaterThan(menu.clientHeight);

		await page.getByRole('menuitem', { name: 'Agent 80' }).click();
		expect(onselect).toHaveBeenCalledWith(80);
	});
});

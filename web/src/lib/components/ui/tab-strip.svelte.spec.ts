import { describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import TabStrip from './tab-strip.svelte';
import { scrollable } from './scrollable.ts';

describe('tab strip', () => {
	it('is a labelled group of toggle buttons with 24 px close buttons', async () => {
		const onselect = vi.fn();
		const onclose = vi.fn();
		await render(TabStrip, {
			label: 'Terminal sessions',
			items: [
				{ id: 'main', label: 'main', closeLabel: 'Close session main' },
				{ id: 'shell-2', label: 'shell-2' }
			],
			active: 'main',
			onselect,
			onclose
		});

		await expect.element(page.getByRole('group', { name: 'Terminal sessions' })).toBeVisible();
		await expect
			.element(page.getByRole('button', { name: 'main', exact: true }))
			.toHaveAttribute('aria-pressed', 'true');
		await expect
			.element(page.getByRole('button', { name: 'shell-2' }))
			.toHaveAttribute('aria-pressed', 'false');
		expect(page.getByRole('tab').all()).toHaveLength(0);
		// Only items with a close label get a close button.
		expect(page.getByRole('button', { name: /^Close/ }).all()).toHaveLength(1);

		const close = page.getByRole('button', { name: 'Close session main' });
		const box = (close.element() as HTMLElement).getBoundingClientRect();
		expect(box.width).toBeGreaterThanOrEqual(24);
		expect(box.height).toBeGreaterThanOrEqual(24);

		await page.getByRole('button', { name: 'shell-2' }).click();
		expect(onselect).toHaveBeenCalledWith('shell-2');
		await close.click();
		expect(onclose).toHaveBeenCalledWith('main');
	});
});

describe('scrollable', () => {
	it('gives a region a tab stop only while its content overflows', async () => {
		const region = document.createElement('pre');
		region.style.cssText = 'width: 100px; height: 40px; overflow: auto; margin: 0';
		region.textContent = 'short';
		document.body.append(region);
		const detach = scrollable(region) as () => void;
		expect(region.hasAttribute('tabindex')).toBe(false);

		region.textContent = 'a much longer line that does not fit\n'.repeat(10);
		await vi.waitFor(() => expect(region.getAttribute('tabindex')).toBe('0'));

		region.textContent = 'short';
		await vi.waitFor(() => expect(region.hasAttribute('tabindex')).toBe(false));

		// A tabindex the element had itself is kept.
		detach();
		const own = document.createElement('div');
		own.setAttribute('tabindex', '-1');
		own.textContent = 'fits';
		document.body.append(own);
		const detachOwn = scrollable(own) as () => void;
		expect(own.getAttribute('tabindex')).toBe('-1');
		detachOwn();
		region.remove();
		own.remove();
	});
});

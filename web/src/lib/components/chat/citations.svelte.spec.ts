import { describe, expect, it } from 'vitest';
import { linkCitations } from './citations.ts';

describe('linkCitations', () => {
	it('turns known [n] into buttons, outside code and only once', () => {
		const root = document.createElement('div');
		root.innerHTML = '<p>Mara keeps it [1][3], see [2].</p><pre><code>arr[1]</code></pre>';
		linkCitations(root, new Set([1, 2]), 'Show source');
		linkCitations(root, new Set([1, 2]), 'Show source');
		const buttons = [...root.querySelectorAll<HTMLButtonElement>('[data-cite]')];
		expect(buttons.map((b) => b.dataset.cite)).toEqual(['1', '2']);
		expect(buttons[0].getAttribute('aria-label')).toBe('Show source 1');
		expect(root.querySelector('p')!.textContent).toBe('Mara keeps it [1][3], see [2].');
		expect(root.querySelector('code')!.textContent).toBe('arr[1]');
	});
});

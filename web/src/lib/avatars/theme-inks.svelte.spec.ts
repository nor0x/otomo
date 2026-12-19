import { describe, expect, it } from 'vitest';
import { flushSync } from 'svelte';
import { themeInks } from './theme-inks.svelte.ts';

describe('theme inks', () => {
	it('reads the theme tokens as hex and follows changes to <html>', async () => {
		const root = document.documentElement;
		root.style.setProperty('--foreground', 'rgb(17, 34, 51)');
		root.style.setProperty('--accent', '#abcdef');
		root.style.setProperty('--accent-foreground', 'oklch(0.35 0.12 150)');
		const seen: string[] = [];
		const stop = $effect.root(() => {
			$effect(() => {
				seen.push(themeInks.current.accent);
			});
		});
		try {
			flushSync();
			expect(themeInks.current.foreground).toBe('#112233');
			expect(themeInks.current.accent).toBe('#abcdef');
			expect(themeInks.current.accentForeground).toMatch(/^#[0-9a-f]{6}$/);

			root.style.setProperty('--accent', '#123456');
			await expect.poll(() => seen.at(-1)).toBe('#123456');
		} finally {
			stop();
			for (const name of ['--foreground', '--accent', '--accent-foreground'])
				root.style.removeProperty(name);
		}
	});
});

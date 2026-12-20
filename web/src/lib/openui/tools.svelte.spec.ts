import { afterEach, describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import OpenUiBlock from './OpenUiBlock.svelte';
import { createOpenUiTools } from './tools.svelte.ts';

// Spec 27 OU-08: an `openui` artifact with `data/sales.csv` reads it through `Query("file", …)` and shows it in a table.

const artifact = { artifactId: '01900000-0000-7000-8000-0000000000c3', version: 2 };
const program = `root = Stack([table])
data = Query("file", {path: "data/sales.csv"}, {rows: []})
table = Table([Column("region", "Region"), Column("total", "Total")], data.rows)`;

describe('the file query tool', () => {
	afterEach(() => vi.unstubAllGlobals());

	it('reads a data file of the shown artifact version once and renders it', async () => {
		const fetch = vi.fn(() =>
			Promise.resolve(new Response('region,total\nNorth,1200\nSouth,800\n'))
		);
		vi.stubGlobal('fetch', fetch);
		const { tools } = createOpenUiTools({ surface: 'artifact', artifact, pressed: null });

		const screen = await render(OpenUiBlock, {
			source: program,
			surface: 'artifact',
			artifact,
			tools
		});
		await expect.poll(() => screen.container.querySelectorAll('tbody tr').length).toBe(2);
		expect(screen.container.querySelector('tbody')!.textContent).toContain('North');
		expect(fetch).toHaveBeenCalledTimes(1);
		expect(String((fetch.mock.calls[0] as unknown[])[0])).toContain(
			`/api/artifacts/${artifact.artifactId}/versions/2/files/data/sales.csv`
		);

		// Only `data/…` files, and only in artifacts.
		await expect(tools.file({ path: '../index.oui' })).rejects.toThrow('Only data/');
		expect(createOpenUiTools({ surface: 'message', pressed: null }).tools.file).toBeUndefined();
	});
});

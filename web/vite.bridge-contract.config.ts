import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vite';

/**
 * The bridge contract page (spec 21 NA-04, D39): a page of its own, built apart from the SPA and
 * bundled into debug builds of the native apps only, at `/_dev/bridge-contract/index.html`.
 * The output has no inline script, so it runs under the bundled SPA's CSP (D38).
 */
export default defineConfig({
	root: fileURLToPath(new URL('./src/dev/bridge-contract', import.meta.url)),
	base: '/_dev/bridge-contract/',
	publicDir: false,
	build: {
		outDir: fileURLToPath(new URL('./build-dev/bridge-contract', import.meta.url)),
		emptyOutDir: true,
		modulePreload: { polyfill: false },
		target: 'es2022'
	}
});

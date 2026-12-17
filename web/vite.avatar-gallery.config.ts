import { fileURLToPath } from 'node:url';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import { defineConfig } from 'vite';

/**
 * The avatar gallery (spec 23 AF-01): a test page built apart from the SPA into build-dev/, never shipped. The e2e test
 * serves it on the server's origin with the SPA's Content-Security-Policy. The output has no inline script.
 */
export default defineConfig({
	plugins: [svelte({ compilerOptions: { runes: true } })],
	root: fileURLToPath(new URL('./src/dev/avatar-gallery', import.meta.url)),
	base: '/_test/avatar-gallery/',
	publicDir: false,
	build: {
		outDir: fileURLToPath(new URL('./build-dev/avatar-gallery', import.meta.url)),
		emptyOutDir: true,
		modulePreload: { polyfill: false },
		target: 'es2022'
	}
});

import { fileURLToPath } from 'node:url';
import tailwindcss from '@tailwindcss/vite';
import { searchForWorkspaceRoot } from 'vite';
import { defineConfig } from 'vitest/config';
import { playwright } from '@vitest/browser-playwright';
import adapter from '@sveltejs/adapter-static';
import { sveltekit } from '@sveltejs/kit/vite';

const server = 'http://127.0.0.1:5280';

export default defineConfig({
	plugins: [
		tailwindcss(),
		sveltekit({
			compilerOptions: {
				// Force runes mode for the project, except for libraries. Can be removed in svelte 6.
				runes: ({ filename }) =>
					filename.split(/[/\\]/).includes('node_modules') ? undefined : true
			},
			// SPA: every unknown path serves index.html; the server does the same in production.
			adapter: adapter({ fallback: 'index.html' }),
			// An open tab notices a new server build within 15 minutes, besides on focus (spec 25 §6.3).
			version: { pollInterval: 15 * 60_000 }
		})
	],
	server: {
		port: 5173,
		strictPort: true,
		// avatomo lives beside web/ (D74); the dev server serves files outside the project only from allowed folders.
		fs: {
			allow: [
				searchForWorkspaceRoot(process.cwd()),
				fileURLToPath(new URL('../avatomo', import.meta.url)),
				// The OpenUI conformance fixtures, which the OpenUiBlock tests load (spec 27 §5.3).
				fileURLToPath(new URL('../tests/fixtures/openui', import.meta.url))
			]
		},
		proxy: {
			'/api': { target: server, changeOrigin: false },
			'/hubs': { target: server, ws: true },
			'/ws': { target: server, ws: true },
			'/mcp': { target: server }
		}
	},
	test: {
		expect: { requireAssertions: true },
		projects: [
			{
				extends: './vite.config.ts',
				test: {
					name: 'client',
					browser: {
						enabled: true,
						provider: playwright(),
						instances: [{ browser: 'chromium', headless: true }]
					},
					include: ['src/**/*.svelte.{test,spec}.{js,ts}']
				}
			},
			{
				extends: './vite.config.ts',
				test: {
					name: 'unit',
					environment: 'node',
					include: ['src/**/*.{test,spec}.{js,ts}'],
					exclude: ['src/**/*.svelte.{test,spec}.{js,ts}']
				}
			}
		]
	}
});

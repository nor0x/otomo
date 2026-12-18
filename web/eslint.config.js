import prettier from 'eslint-config-prettier';
import path from 'node:path';
import js from '@eslint/js';
import svelte from 'eslint-plugin-svelte';
import { defineConfig, includeIgnoreFile } from 'eslint/config';
import globals from 'globals';
import ts from 'typescript-eslint';

const gitignorePath = path.resolve(import.meta.dirname, '.gitignore');

export default defineConfig(
	includeIgnoreFile(gitignorePath),
	{
		// The script block SDK runs inside block frames (plain browser JavaScript, spec 26 §5.6), not in the app.
		ignores: ['src/lib/api/schema.d.ts', 'src/lib/vendor/avatomo/avatomo.js', 'src/lib/home/sdk/**']
	},
	js.configs.recommended,
	ts.configs.recommendedTypeChecked,
	svelte.configs.recommended,
	prettier,
	svelte.configs.prettier,
	{
		languageOptions: {
			parserOptions: { projectService: true },
			globals: { ...globals.browser, ...globals.node }
		},
		rules: {
			// typescript-eslint strongly recommend that you do not use the no-undef lint rule on TypeScript projects.
			// see: https://typescript-eslint.io/troubleshooting/faqs/eslint/#i-get-errors-from-the-no-undef-rule-about-global-variables-not-being-defined-even-though-there-are-no-typescript-errors
			'no-undef': 'off'
		}
	},
	{
		files: ['**/*.svelte', '**/*.svelte.ts', '**/*.svelte.js'],
		languageOptions: {
			parserOptions: {
				projectService: true,
				extraFileExtensions: ['.svelte'],
				parser: ts.parser
			}
		}
	},
	{
		// The push service worker is plain JavaScript outside the TypeScript project.
		files: ['static/**/*.js'],
		extends: [ts.configs.disableTypeChecked],
		languageOptions: {
			parserOptions: { projectService: false, program: null },
			globals: globals.serviceworker
		}
	},
	{
		rules: {
			// The SPA is always served from the root (server and native web views), so there is no base
			// path to resolve; dynamic paths such as `?next=` cannot be typed route IDs anyway.
			'svelte/no-navigation-without-resolve': 'off'
		}
	}
);

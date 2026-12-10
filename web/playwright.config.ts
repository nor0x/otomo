import { defineConfig } from '@playwright/test';

// End-to-end tests run against the real server, which serves the built SPA (see scripts/e2e.sh).
const port = Number(process.env.OTOMO_E2E_PORT ?? 5290);

export default defineConfig({
	testDir: 'tests/e2e',
	testMatch: '**/*.e2e.ts',
	fullyParallel: false,
	workers: 1,
	retries: process.env.CI ? 1 : 0,
	reporter: process.env.CI ? [['list'], ['html', { open: 'never' }]] : 'list',
	use: { baseURL: `http://127.0.0.1:${port}`, trace: 'retain-on-failure' },
	webServer: {
		command: '../scripts/e2e-server.sh',
		url: `http://127.0.0.1:${port}/health/live`,
		reuseExistingServer: false,
		timeout: 180_000,
		env: { OTOMO_E2E_PORT: String(port) }
	}
});

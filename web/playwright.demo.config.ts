import { defineConfig } from '@playwright/test';

// The readme's screenshots: a throwaway server (scripts/e2e-server.sh) filled with demo agents whose scripted models
// live in tests/demo/scripts. Not part of the e2e suite; run with `npm run screenshots`.
const port = Number(process.env.OTOMO_DEMO_PORT ?? 5390);
const mockPort = Number(process.env.OTOMO_DEMO_MOCK_PORT ?? 5391);
const mcpPort = Number(process.env.OTOMO_DEMO_MCP_PORT ?? 5392);

export default defineConfig({
	testDir: 'tests/demo',
	testMatch: '**/*.demo.ts',
	fullyParallel: false,
	workers: 1,
	reporter: 'list',
	use: { baseURL: `http://127.0.0.1:${port}` },
	webServer: {
		command: '../scripts/e2e-server.sh',
		url: `http://127.0.0.1:${port}/health/live`,
		reuseExistingServer: false,
		timeout: 180_000,
		env: {
			OTOMO_E2E_PORT: String(port),
			OTOMO_E2E_MOCK_PORT: String(mockPort),
			OTOMO_E2E_MCP_PORT: String(mcpPort),
			OTOMO_E2E_SCRIPTS_DIR: new URL('tests/demo/scripts', import.meta.url).pathname,
			// The working agents fetch from local endpoints that never answer, so they stay at work for the screenshot.
			OTOMO__RUNTIME__WEBFETCH__ALLOWPRIVATENETWORKS: 'true',
			OTOMO__RUNTIME__WEBFETCH__TIMEOUTSECONDS: '600'
		}
	}
});

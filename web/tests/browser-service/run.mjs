// Runs the node tests of the sandbox browser service (sandbox/browser/test/, spec 10 BR-01) with this package's
// Playwright and its Chromium, so `npm test` covers them. OTOMO_CHROMIUM picks another Chromium.
import { spawnSync } from 'node:child_process';
import path from 'node:path';

const web = path.resolve(import.meta.dirname, '../..');
const tests = path.resolve(web, '../sandbox/browser/test/browser.test.mjs');
const result = spawnSync(process.execPath, ['--test', '--test-concurrency=1', tests], {
	stdio: 'inherit',
	env: { ...process.env, NODE_PATH: path.join(web, 'node_modules') }
});
process.exit(result.status ?? 1);

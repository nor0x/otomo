// NA-05's automated Linux test (spec 21 §9.1): the Linux head with its embedded server, driven from outside.
// Run through scripts/test-native-linux.sh, which provides the headless session (sway, private D-Bus, private XDG
// folders) and these variables: OTOMO_TEST_APP (the app's launcher), OTOMO_TEST_WORK (work folder), XDG_DATA_HOME.
// With --published (NA-06) also OTOMO_TEST_PUBLISHED (the self-contained publish folder) and OTOMO_TEST_DOTNET_ROOTS
// (.NET installations no process may load from); the test then runs without DOTNET_ROOT and without dotnet on PATH.
// The app has no test code: the test reads the process table and files, closes the window with swaymsg, sends
// signals, and looks into the page through WebKit's remote inspector. Tokens are kept in memory only and never printed.
import { spawn, execFileSync } from 'node:child_process';
import { createServer } from 'node:net';
import {
	closeSync,
	constants,
	cpSync,
	existsSync,
	mkdirSync,
	openSync,
	readFileSync,
	readdirSync,
	realpathSync,
	statSync,
	writeFileSync
} from 'node:fs';
import { delimiter, join } from 'node:path';
import { Inspector, mask, sleep } from './inspector.mjs';

const APP = required('OTOMO_TEST_APP');
const WORK = required('OTOMO_TEST_WORK');
const DATA = join(required('XDG_DATA_HOME'), 'otomo');
const ARTIFACTS = join(WORK, 'artifacts');
const TOKEN_FILE = join(DATA, 'embedded.token');
const INFO_FILE = join(DATA, 'embedded.json');
const SETTINGS_FILE = join(DATA, 'desktop.json');
// NA-06: the Release publish folder, or null for the debug build (which has the contract page and the dev fallback).
const PUBLISHED = process.env.OTOMO_TEST_PUBLISHED || null;
const BUNDLED_SERVER = PUBLISHED && join(PUBLISHED, 'server', 'linux-x64', 'otomo-server');
const DOTNET_ROOTS = (process.env.OTOMO_TEST_DOTNET_ROOTS ?? '').split(':').filter(Boolean);

const results = [];
const tokens = new Set();
const appLogs = [];
const started = new Set(); // every process this test started or saw started for it, to clean up after a failure

function required(name) {
	const value = process.env[name];
	if (!value) throw new Error(`${name} is not set; run scripts/test-native-linux.sh`);
	return value;
}

function check(name, ok, detail = '') {
	results.push({ name, ok: Boolean(ok), detail });
	console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? ` — ${detail}` : ''}`);
	return Boolean(ok);
}

// --- processes -----------------------------------------------------------------------------------------------------

function alive(pid) {
	try {
		process.kill(pid, 0);
		// A zombie still answers kill(0): it has exited.
		return !/^\d+ \(.*\) Z /.test(readFileSync(`/proc/${pid}/stat`, 'utf8'));
	} catch {
		return false;
	}
}

/** otomo-server processes whose parent is <parent>. */
function serverChildren(parent) {
	const pids = [];
	for (const entry of readdirSync('/proc')) {
		if (!/^\d+$/.test(entry)) continue;
		try {
			const stat = readFileSync(`/proc/${entry}/stat`, 'utf8');
			const match = /^\d+ \((.*)\) \S+ (\d+)/.exec(stat);
			if (match && match[1] === 'otomo-server' && Number(match[2]) === parent) pids.push(Number(entry));
		} catch {
			// gone
		}
	}
	return pids;
}

function cmdline(pid) {
	return readFileSync(`/proc/${pid}/cmdline`, 'utf8').split('\0').filter(Boolean);
}

async function until(condition, timeoutMs, what) {
	const deadline = Date.now() + timeoutMs;
	while (Date.now() < deadline) {
		const value = await condition();
		if (value) return value;
		await sleep(100);
	}
	throw new Error(`timed out after ${timeoutMs} ms waiting for ${what}`);
}

function freePort() {
	return new Promise((resolve, reject) => {
		const server = createServer();
		server.listen(0, '127.0.0.1', () => {
			const { port } = server.address();
			server.close(() => resolve(port));
		});
		server.on('error', reject);
	});
}

/** Files from a .NET installation outside the publish folder that the process has mapped (NA-06). */
function dotnetOutside(pid) {
	const paths = new Set();
	for (const line of readFileSync(`/proc/${pid}/maps`, 'utf8').split('\n')) {
		const path = line.split(/\s+/).slice(5).join(' ');
		if (path.startsWith('/') && DOTNET_ROOTS.some((root) => path === root || path.startsWith(root + '/'))) paths.add(path);
	}
	return [...paths];
}

function mapped(pid, name) {
	return readFileSync(`/proc/${pid}/maps`, 'utf8').split('\n').map((l) => l.split(/\s+/).slice(5).join(' ')).find((p) => p.endsWith('/' + name));
}

class App {
	static async launch(name, launcher = APP) {
		const inspectorPort = await freePort();
		const log = join(ARTIFACTS, `app-${name}.log`);
		appLogs.push(log);
		const fd = openSync(log, 'w');
		const child = spawn(launcher, [], {
			env: { ...process.env, WEBKIT_INSPECTOR_HTTP_SERVER: `127.0.0.1:${inspectorPort}` },
			stdio: ['ignore', fd, fd]
		});
		closeSync(fd);
		started.add(child.pid);
		const app = new App(name, child, inspectorPort, log);
		child.on('exit', (code, signal) => (app.exit = { code, signal }));
		return app;
	}

	constructor(name, child, inspectorPort, log) {
		this.name = name;
		this.child = child;
		this.pid = child.pid;
		this.inspectorPort = inspectorPort;
		this.logFile = log;
		this.exit = null;
	}

	log() {
		return readFileSync(this.logFile, 'utf8');
	}

	async server(timeoutMs = 60_000) {
		const pid = await until(() => serverChildren(this.pid)[0], timeoutMs, `${this.name}: otomo-server child`);
		started.add(pid);
		return pid;
	}

	async ready(timeoutMs = 90_000) {
		await until(() => /The embedded server is ready|Reconnected to the embedded server/.test(this.log()), timeoutMs, `${this.name}: server ready`);
	}

	async inspector() {
		if (!this.inspected) {
			try {
				this.inspected = await Inspector.connect(this.inspectorPort);
			} catch (e) {
				this.screenshot('no-inspector');
				throw e;
			}
			await this.inspected.enableConsole();
		}
		return this.inspected;
	}

	/** Closes the window the way a user does (the compositor asks the toplevel to close). */
	closeWindow() {
		execFileSync('swaymsg', ['[pid=' + this.pid + '] kill'], { stdio: 'ignore' });
	}

	async exited(timeoutMs) {
		await until(() => this.exit !== null, timeoutMs, `${this.name}: app exit`);
		this.inspected?.close();
		return this.exit;
	}

	screenshot(name) {
		try {
			execFileSync('grim', ['-o', 'HEADLESS-1', join(ARTIFACTS, `${this.name}-${name}.png`)], { stdio: 'ignore' });
		} catch {
			// Screenshots are artifacts only.
		}
	}
}

function readToken() {
	const token = readFileSync(TOKEN_FILE, 'utf8').trim();
	tokens.add(token);
	return token;
}

function mode(path) {
	return (statSync(path).mode & 0o777).toString(8);
}

async function healthy(port) {
	try {
		const response = await fetch(`http://127.0.0.1:${port}/health/ready`, { signal: AbortSignal.timeout(3000) });
		return response.ok;
	} catch {
		return false;
	}
}

function listeningPort(pid) {
	const out = execFileSync('ss', ['-Hltnp'], { encoding: 'utf8' });
	const line = out.split('\n').find((l) => l.includes(`pid=${pid},`));
	return line ? Number(/127\.0\.0\.1:(\d+)/.exec(line)?.[1]) : null;
}

// --- page checks ---------------------------------------------------------------------------------------------------

const CONNECTED = `document.querySelector('[data-testid="connection-indicator"]')?.dataset.status === 'connected'`;

async function overviewConnected(page, timeoutMs = 60_000) {
	await page.waitFor(`location.origin === 'app://0.0.0.1' && location.pathname === '/' && ${CONNECTED}`, {
		timeoutMs,
		what: 'the overview with SignalR connected'
	});
}

/** The connection the bridge gives the page, compared in the page so the token never leaves it. */
async function connectionMatches(page, port, token) {
	const json = JSON.stringify(token);
	return page.evaluate(`window.__OTOMO_NATIVE__.invoke('getConnection').then(c => ({
		baseUrl: c.baseUrl, profileId: c.profileId, tokenMatches: c.token === ${json} }))`).then((c) => ({
		...c,
		ok: c.baseUrl === `http://127.0.0.1:${port}` && c.profileId === 'local' && c.tokenMatches
	}));
}

async function contractPage(page, sideEffects) {
	const path = `/_dev/bridge-contract/index.html${sideEffects ? '?sideEffects=1' : ''}`;
	const search = sideEffects ? '?sideEffects=1' : '';
	// Forget the previous page's result, so the wait below sees only the new page's.
	await page.evaluate(`delete document.body.dataset.status, location.assign(${JSON.stringify(path)}), true`);
	await page.waitFor(`location.pathname === '/_dev/bridge-contract/index.html' && location.search === ${JSON.stringify(search)} && ['pass', 'fail'].includes(document.body.dataset.status)`, {
		timeoutMs: 60_000,
		what: `the contract page${sideEffects ? ' with side effects' : ''}`
	});
	return page.evaluate(`({
		status: document.body.dataset.status,
		passed: Number(document.body.dataset.passed),
		failed: Number(document.body.dataset.failed),
		skipped: Number(document.body.dataset.skipped),
		rows: [...document.querySelectorAll('#results tr')].filter(r => r.dataset.status !== 'pass')
			.map(r => [...r.cells].map(c => c.textContent).join(' | '))
	})`);
}

function cspViolations(page) {
	return page.console.filter((m) => /Refused to|Content Security Policy|securitypolicyviolation/i.test(m));
}

// --- the scenarios -------------------------------------------------------------------------------------------------

async function scenarioStartKillQuit() {
	console.log(`\n# 1. Start, ${PUBLISHED ? 'no contract page in a release build' : 'bridge contract'}, kill → restart, close the window → server stops`);
	const app = await App.launch('start');
	await until(() => /otomo-server started as process/.test(app.log()), 60_000, 'the launch');
	await sleep(500);
	app.screenshot('splash');
	const server = await app.server();
	const args = cmdline(server);
	if (PUBLISHED) {
		check('the app started the bundled otomo-server from server/linux-x64/', realpathSync(`/proc/${server}/exe`) === realpathSync(BUNDLED_SERVER), realpathSync(`/proc/${server}/exe`));
		const coreclr = mapped(app.pid, 'libcoreclr.so');
		check('the app runs on the runtime in its publish folder', coreclr && realpathSync(coreclr).startsWith(realpathSync(PUBLISHED) + '/'), coreclr ?? 'libcoreclr.so not mapped');
		const outside = [...dotnetOutside(app.pid), ...dotnetOutside(server)];
		check(`neither process loads anything from a .NET installation (${DOTNET_ROOTS.join(', ')})`, DOTNET_ROOTS.length > 0 && outside.length === 0, outside.slice(0, 3).join(', '));
	}
	check('otomo-server runs as a child of the app with the embedded arguments',
		args.includes('--mode') && args.includes('embedded') && args.includes('--embedded-token-file') && args.includes(String(app.pid)) && args.includes('--parent-pid'),
		`pid ${server}`);
	await app.ready();
	const port = listeningPort(server);
	check('it listens on 127.0.0.1 only', port && execFileSync('ss', ['-Hltnp'], { encoding: 'utf8' }).split('\n').filter((l) => l.includes(`pid=${server},`)).every((l) => l.includes('127.0.0.1:')), `port ${port}`);
	check('the token file is 0600 and the data folder 0700', mode(TOKEN_FILE) === '600' && mode(DATA) === '700', `${mode(TOKEN_FILE)}, ${mode(DATA)}`);
	const token = readToken();
	check('the token is an ote_ token and not on the command line', /^ote_[A-Za-z0-9_-]{43}$/.test(token) && !args.some((a) => a.includes(token)));
	check('no embedded.json without keep-running', !existsSync(INFO_FILE));

	const page = await app.inspector();
	await overviewConnected(page);
	check('the SPA left /connect and shows the overview with SignalR connected', true);
	const connection = await connectionMatches(page, port, token);
	check('getConnection returns the embedded server, its token and profile "local"', connection.ok, `${connection.baseUrl} ${connection.profileId}`);
	const context = await page.evaluate(`({ origin: location.origin, secure: isSecureContext, title: document.title })`);
	check('the page is on the bundled origin, a secure context', context.origin === 'app://0.0.0.1' && context.secure, `${context.origin} "${context.title}"`);
	app.screenshot('overview');

	if (PUBLISHED) {
		// D39: release builds contain no developer page.
		const status = await page.evaluate(`fetch('/_dev/bridge-contract/index.html').then(r => r.status)`);
		check('the bridge contract page is not in the release build (404)', status === 404, `status ${status}`);
	} else {
		const contract = await contractPage(page, false);
		check('bridge contract page passes', contract.status === 'pass', `${contract.passed} passed, ${contract.failed} failed, ${contract.skipped} skipped${contract.rows.length ? `; ${contract.rows.join('; ')}` : ''}`);
		const contractSide = await contractPage(page, true);
		check('bridge contract page with ?sideEffects=1 passes', contractSide.status === 'pass', `${contractSide.passed} passed, ${contractSide.failed} failed, ${contractSide.skipped} skipped${contractSide.rows.length ? `; ${contractSide.rows.join('; ')}` : ''}`);
		app.screenshot('contract');
		await page.evaluate(`location.assign('/'), true`);
		await overviewConnected(page);
	}
	const violations = cspViolations(page);
	check('no CSP violation in the console', violations.length === 0, violations.slice(0, 3).join(' / '));

	// Kill the server: the app restarts it on the same port with the same token; the SPA reconnects without a reload.
	await page.evaluate(`window.__na05NoReload = true`);
	const killedAt = Date.now();
	process.kill(server, 'SIGKILL');
	const second = await until(() => serverChildren(app.pid).find((p) => p !== server), 30_000, 'the restarted server');
	started.add(second);
	await until(() => listeningPort(second) === port, 60_000, 'the restarted server on the same port');
	await page.waitFor(`${CONNECTED} && window.__na05NoReload === true`, { timeoutMs: 60_000, what: 'SignalR reconnected without a reload' });
	check('killing otomo-server restarts it and the SPA reconnects (no reload)', true,
		`new pid ${second}, same port ${port}, connected again after ${((Date.now() - killedAt) / 1000).toFixed(1)} s`);
	check('the restart keeps the token (same file, still 0600)', readToken() === token && mode(TOKEN_FILE) === '600');
	check('the app logged the crash and the restart', /stopped unexpectedly/.test(app.log()) && /Restarting the embedded server \(1 of 3\)/.test(app.log()));

	const closedAt = Date.now();
	app.closeWindow();
	await until(() => !alive(second), 30_000, 'the server to stop after the window closed');
	const stoppedIn = (Date.now() - closedAt) / 1000;
	const exit = await app.exited(35_000);
	check('closing the window stops the server within 30 s', stoppedIn <= 30, `${stoppedIn.toFixed(1)} s, app exit ${exit.code ?? exit.signal}`);
	check('it was a graceful shutdown, not a kill', /has stopped/.test(app.log()) && !/killing it/.test(app.log()));
	check('stopping deletes the token file', !existsSync(TOKEN_FILE));
	return token;
}

async function scenarioSigterm(previousToken) {
	console.log('\n# 2. A new token per launch; SIGTERM to the app stops the server');
	const app = await App.launch('sigterm');
	const server = await app.server();
	await app.ready();
	const token = readToken();
	check('the token changes on every launch', token !== previousToken && mode(TOKEN_FILE) === '600');
	const page = await app.inspector();
	await overviewConnected(page);
	const sentAt = Date.now();
	process.kill(app.pid, 'SIGTERM');
	await until(() => !alive(server), 30_000, 'the server to stop after SIGTERM');
	const exit = await app.exited(35_000);
	check('SIGTERM to the app stops the server within 30 s', true, `${((Date.now() - sentAt) / 1000).toFixed(1)} s, app exit ${exit.code ?? exit.signal}`);
}

async function scenarioCrashBudget() {
	console.log('\n# 3. Four crashes within 5 minutes → error screen, no more restarts');
	const app = await App.launch('crashes');
	let server = await app.server();
	await app.ready();
	for (let crash = 1; crash <= 4; crash++) {
		await until(() => listeningPort(server), 60_000, `server ${crash} listening`);
		process.kill(server, 'SIGKILL');
		if (crash < 4) {
			const old = server;
			server = await until(() => serverChildren(app.pid).find((p) => p !== old), 30_000, `restart ${crash}`);
			started.add(server);
		}
	}
	await until(() => /crashed after 3 restarts within 5 minutes/.test(app.log()), 30_000, 'the manager to give up');
	await sleep(3000);
	check('after 3 restarts the 4th crash is final: no server runs', serverChildren(app.pid).length === 0);
	app.screenshot('error-screen');
	app.closeWindow();
	const exit = await app.exited(35_000);
	check('the app closes from the error screen', true, `exit ${exit.code ?? exit.signal}`);
}

async function scenarioKeepRunning() {
	console.log('\n# 4. Keep running: the server survives the app and the next launch reconnects');
	mkdirSync(DATA, { recursive: true, mode: 0o700 });
	writeFileSync(SETTINGS_FILE, JSON.stringify({ keepServerRunning: true }));
	const first = await App.launch('keep-1');
	const server = await first.server();
	await first.ready();
	const port = listeningPort(server);
	check('started without --parent-pid', !cmdline(server).includes('--parent-pid'));
	const info = JSON.parse(readFileSync(INFO_FILE, 'utf8'));
	const token = readToken();
	check('embedded.json names port, token file and pid, without the token',
		info.port === port && info.tokenFile === TOKEN_FILE && info.pid === server && !readFileSync(INFO_FILE, 'utf8').includes(token));
	first.closeWindow();
	await first.exited(35_000);
	await sleep(3000);
	check('closing the app leaves the server running and ready', alive(server) && (await healthy(port)), `pid ${server}`);

	const second = await App.launch('keep-2');
	await second.ready();
	check('the next launch reconnects instead of starting a server', /Reconnected to the embedded server kept running/.test(second.log()) && serverChildren(second.pid).length === 0);
	const page = await second.inspector();
	await overviewConnected(page);
	const connection = await connectionMatches(page, port, token);
	check('the SPA is connected to the kept server', connection.ok, connection.baseUrl);

	writeFileSync(SETTINGS_FILE, JSON.stringify({ keepServerRunning: false }));
	const closedAt = Date.now();
	second.closeWindow();
	await until(() => !alive(server), 30_000, 'the kept server to stop');
	await second.exited(35_000);
	check('with the setting off again, closing the app stops it within 30 s', true, `${((Date.now() - closedAt) / 1000).toFixed(1)} s`);
	check('embedded.json and the token file are gone', !existsSync(INFO_FILE) && !existsSync(TOKEN_FILE));
}

function checkPublishFolder() {
	console.log('\n# 0. The publish folder (Release, self-contained) and an environment without .NET');
	check('server/linux-x64/otomo-server is there and executable', existsSync(BUNDLED_SERVER) && (statSync(BUNDLED_SERVER).mode & 0o100) !== 0);
	check('no bridge contract page in the bundle (wwwroot/_dev)', existsSync(join(PUBLISHED, 'wwwroot', 'index.html')) && !existsSync(join(PUBLISHED, 'wwwroot', '_dev')));
	check('the release build records no development server folder', !readFileSync(join(PUBLISHED, 'Otomo.App.Linux.dll')).includes('OtomoDevServerDirectory'));
	const runtimeConfig = JSON.parse(readFileSync(join(PUBLISHED, 'Otomo.App.Linux.runtimeconfig.json'), 'utf8'));
	check('the app is self-contained (its runtime config names no shared framework)', !runtimeConfig.runtimeOptions?.framework && !runtimeConfig.runtimeOptions?.frameworks, JSON.stringify(runtimeConfig.runtimeOptions?.includedFrameworks?.map((f) => `${f.name} ${f.version}`) ?? []));
	const onPath = (process.env.PATH ?? '').split(delimiter).filter((d) => d && existsSync(join(d, 'dotnet')));
	const root = process.env.DOTNET_ROOT ?? '';
	check('the test runs without dotnet on PATH and with an empty DOTNET_ROOT', onPath.length === 0 && (!root || readdirSync(root).length === 0), `PATH has dotnet in: ${onPath.join(', ') || 'none'}`);
}

async function scenarioMissingServer() {
	console.log('\n# 5. (--published) A release build without server/ shows the error screen and has no fallback');
	// A copy without server/ (links would not do: the host resolves them, and the app's folder would be the original).
	const shadow = join(WORK, 'without-server');
	cpSync(PUBLISHED, shadow, {
		recursive: true,
		mode: constants.COPYFILE_FICLONE,
		filter: (source) => source !== join(PUBLISHED, 'server')
	});
	const app = await App.launch('missing', join(shadow, 'Otomo.App.Linux'));
	const looked = await until(() => /otomo-server was not found; looked at: (.*)/.exec(app.log())?.[1], 60_000, 'the not-found error');
	const candidates = looked.split(', ').map((p) => p.trim());
	check('it looked only at server/linux-x64/otomo-server next to the app', candidates.length === 1 && candidates[0] === join(shadow, 'server', 'linux-x64', 'otomo-server'), looked);
	await sleep(1000);
	check('no otomo-server runs', serverChildren(app.pid).length === 0);
	app.screenshot('missing-server');
	app.closeWindow();
	const exit = await app.exited(35_000);
	check('the app closes from the error screen', true, `exit ${exit.code ?? exit.signal}`);
}

function scanForTokens() {
	console.log('\n# 6. The token is in no log');
	const files = [...appLogs, join(ARTIFACTS, 'sway.log')];
	const logs = join(DATA, 'logs');
	if (existsSync(logs)) files.push(...readdirSync(logs).map((f) => join(logs, f)));
	const hits = files.filter((f) => {
		const text = readFileSync(f, 'utf8');
		return [...tokens].some((t) => text.includes(t));
	});
	check(`no token (${tokens.size} seen) in the app's logs or the server's log files (${files.length} files)`, tokens.size > 0 && hits.length === 0, hits.join(', '));
}

async function main() {
	// OTOMO_TEST_ONLY=start,sigterm,crashes,keep,missing runs some of the scenarios (while working on one).
	const only = process.env.OTOMO_TEST_ONLY?.split(',');
	const run = (name) => !only || only.includes(name);
	try {
		let token = null;
		if (PUBLISHED) checkPublishFolder();
		if (run('start')) token = await scenarioStartKillQuit();
		if (run('sigterm')) await scenarioSigterm(token);
		if (run('crashes')) await scenarioCrashBudget();
		if (run('keep')) await scenarioKeepRunning();
		if (PUBLISHED && run('missing')) await scenarioMissingServer();
		scanForTokens();
	} catch (e) {
		check('the test ran to the end', false, mask(e.message));
	} finally {
		for (const pid of started) {
			if (alive(pid)) {
				console.log(`cleaning up process ${pid}`);
				try {
					process.kill(pid, 'SIGKILL');
				} catch {
					// gone
				}
			}
		}
	}
	const failed = results.filter((r) => !r.ok);
	console.log(`\n${failed.length ? 'FAIL' : 'PASS'}: ${results.length - failed.length} passed, ${failed.length} failed`);
	process.exitCode = failed.length ? 1 : 0;
}

await main();

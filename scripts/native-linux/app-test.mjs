// NA-05's automated Linux test (spec 21 §9.1): the Linux head with its embedded server, driven from outside.
// Run through scripts/test-native-linux.sh, which provides the headless session (sway, private D-Bus, private XDG
// folders) and these variables: OTOMO_TEST_APP (the app's launcher), OTOMO_TEST_WORK (work folder), XDG_DATA_HOME.
// With --published (NA-06) also OTOMO_TEST_PUBLISHED (the self-contained publish folder) and OTOMO_TEST_DOTNET_ROOTS
// (.NET installations no process may load from); the test then runs without DOTNET_ROOT and without dotnet on PATH.
// With --appimage (NA-10) OTOMO_TEST_APP is the AppImage, OTOMO_TEST_APPIMAGE names it too, and OTOMO_TEST_PUBLISHED is
// usr/bin in a mount the shell script keeps for the whole run; every launch mounts the AppImage again under
// TMPDIR, and the app is the launched process or the descendant that runs usr/bin/Otomo.App.Linux.
// AU-06's update scenario (scripts/test-app-update.sh, with --appimage) also needs OTOMO_TEST_UPDATE_FEED (the folder of
// a newer version's Velopack feed, which the app is given as OTOMO_UPDATE_URL), OTOMO_TEST_UPDATE_FROM and _TO (both
// versions) and OTOMO_TEST_UPDATE_IMAGE (the newer AppImage, which the updater must put in place of OTOMO_TEST_APP).
// NA-07's pairing scenario also needs OTOMO_TEST_REMOTE_SERVER (an otomo-server to run as a second, remote server in
// server mode) and starts gnome-keyring-daemon on the session's private bus as the Secret Service.
// NA-08's integrations scenario also needs OTOMO_TEST_NOTIFICATION_SERVER (the notification stand-in, run on the
// private bus) and the recorder stand-in the shell script installs (artifacts/opened.txt); file dialogs are driven
// with wtype.
// The app has no test code: the test reads the process table and files, closes the window with swaymsg, sends
// signals, types with wtype, and looks into the page through WebKit's remote inspector. Tokens are kept in memory only
// and never printed.
import { spawn, spawnSync, execFileSync } from 'node:child_process';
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
	readlinkSync,
	realpathSync,
	rmSync,
	statSync,
	writeFileSync
} from 'node:fs';
import { createHash, randomBytes } from 'node:crypto';
import { tmpdir } from 'node:os';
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
// NA-10: the AppImage under test, or null; its launches mount it under TMPDIR.
const APPIMAGE = process.env.OTOMO_TEST_APPIMAGE || null;
const APP_EXECUTABLE = '/usr/bin/Otomo.App.Linux';
// NA-07: the server binary the pairing scenario runs as a remote server, its data folder, and the app's preferences.
const REMOTE_SERVER = process.env.OTOMO_TEST_REMOTE_SERVER || null;
const REMOTE_DATA = join(WORK, 'remote-server');
const PREFERENCES_FILE = join(DATA, 'preferences.json');
// NA-08: the stand-ins' records.
const NOTIFICATION_SERVER = process.env.OTOMO_TEST_NOTIFICATION_SERVER || null;
const NOTIFICATIONS_FILE = join(ARTIFACTS, 'notifications.jsonl');
const OPENED_FILE = join(ARTIFACTS, 'opened.txt');
// AU-06 (scripts/test-app-update.sh): the feed folder of version B, both versions, and B's AppImage.
const UPDATE_FEED = process.env.OTOMO_TEST_UPDATE_FEED || null;
const UPDATE_FROM = process.env.OTOMO_TEST_UPDATE_FROM || null;
const UPDATE_TO = process.env.OTOMO_TEST_UPDATE_TO || null;
const UPDATE_IMAGE = process.env.OTOMO_TEST_UPDATE_IMAGE || null;
const VELOPACK_DIR = '/var/tmp/velopack/io.otomo.app';
const PAIR_LINK = `otomo://pair?url=${Buffer.from('https://otomo.example.com').toString('base64url')}&code=K7QP-M3XD`;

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

/** The parent process ID of <pid>, or 0. */
function parentOf(pid) {
	try {
		return Number(/^\d+ \(.*\) \S+ (\d+)/.exec(readFileSync(`/proc/${pid}/stat`, 'utf8'))?.[1] ?? 0);
	} catch {
		return 0;
	}
}

function exePath(pid) {
	try {
		return realpathSync(`/proc/${pid}/exe`);
	} catch {
		return null;
	}
}

function environ(pid) {
	return Object.fromEntries(readFileSync(`/proc/${pid}/environ`, 'utf8').split('\0').filter(Boolean)
		.map((pair) => [pair.slice(0, pair.indexOf('=')), pair.slice(pair.indexOf('=') + 1)]));
}

/**
 * NA-10: the app process of an AppImage launch: <root> itself or the descendant that runs usr/bin/Otomo.App.Linux
 * from a mount (a plain type 2 runtime and AppImageLauncher's bypass keep different parents), or null while it starts.
 */
function appimageApp(root) {
	const isApp = (pid) => exePath(pid)?.endsWith(APP_EXECUTABLE);
	if (isApp(root)) return root;
	const pids = readdirSync('/proc').filter((e) => /^\d+$/.test(e)).map(Number);
	const descends = (pid) => {
		for (let p = parentOf(pid), hops = 0; p > 1 && hops < 16; p = parentOf(p), hops++) if (p === root) return true;
		return false;
	};
	return pids.find((pid) => descends(pid) && isApp(pid)) ?? null;
}

/** NA-10: the mount points of the app's AppImage launches (under TMPDIR; not the shell script's own mount). */
function appimageMounts() {
	const base = tmpdir() + '/';
	return readFileSync('/proc/self/mounts', 'utf8').split('\n').map((l) => l.split(' ')[1]).filter((m) => m?.startsWith(base + '.mount_'));
}

/** The folder the app runs from: the publish folder, or usr/bin in its own AppImage mount (NA-10). */
function appFolder(pid) {
	return APPIMAGE ? environ(pid).APPDIR + '/usr/bin' : PUBLISHED;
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
	static async launch(name, launcher = APP, args = [], env = {}) {
		const inspectorPort = await freePort();
		const log = join(ARTIFACTS, `app-${name}.log`);
		appLogs.push(log);
		const fd = openSync(log, 'w');
		const child = spawn(launcher, args, {
			env: { ...process.env, ...env, WEBKIT_INSPECTOR_HTTP_SERVER: `127.0.0.1:${inspectorPort}` },
			stdio: ['ignore', fd, fd]
		});
		closeSync(fd);
		started.add(child.pid);
		const app = new App(name, child, inspectorPort, log);
		child.on('exit', (code, signal) => (app.exit = { code, signal }));
		if (APPIMAGE && launcher === APP) {
			// The AppImage's runtime mounts it and starts the app, as itself or as a child (NA-10).
			app.runtimePid = child.pid;
			app.pid = await until(() => {
				if (app.exit) throw new Error(`${name}: the AppImage ended before the app started (${JSON.stringify(app.exit)})`);
				return appimageApp(child.pid);
			}, 30_000, `${name}: the app from the AppImage`);
			started.add(app.pid);
			app.mount = environ(app.pid).APPDIR;
		}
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
		if (this.runtimePid && this.runtimePid !== this.pid) {
			// NA-10: the app ends first; its runtime keeps serving the mount while anything started from it runs (a
			// kept server), so its exit is awaited only briefly.
			await until(() => !alive(this.pid), timeoutMs, `${this.name}: app exit`);
			await until(() => this.exit !== null, 5_000, `${this.name}: AppImage runtime exit`).catch(() => null);
			this.inspected?.close();
			return this.exit ?? { code: null, signal: 'the app ended; its AppImage runtime still runs' };
		}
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
		const folder = appFolder(app.pid);
		if (APPIMAGE) {
			const env = environ(app.pid);
			check('the app runs from its own read-only mount of the AppImage (APPIMAGE, APPDIR under TMPDIR)',
				realpathSync(env.APPIMAGE) === realpathSync(APPIMAGE) && appimageMounts().includes(env.APPDIR), env.APPDIR);
		}
		const where = APPIMAGE ? "the AppImage's usr/bin" : 'its publish folder';
		check(`the app started the bundled otomo-server from server/linux-x64/ in ${where}`, realpathSync(`/proc/${server}/exe`) === realpathSync(join(folder, 'server', 'linux-x64', 'otomo-server')), realpathSync(`/proc/${server}/exe`));
		const coreclr = mapped(app.pid, 'libcoreclr.so');
		check(`the app runs on the runtime in ${where}`, coreclr && realpathSync(coreclr).startsWith(realpathSync(folder) + '/'), coreclr ?? 'libcoreclr.so not mapped');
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
		// Its pickAndUploadFiles call opens the GTK file dialog (NA-08): Escape dismisses it, which resolves with [].
		const dismissed = dismissDialogs('Attach files');
		const contractSide = await contractPage(page, true).finally(() => dismissed.stop());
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
	if (APPIMAGE) {
		await until(() => !appimageMounts().includes(app.mount), 10_000, 'the AppImage mount to go').catch(() => null);
		check('once the app and its server ended, the AppImage is unmounted', !appimageMounts().includes(app.mount), app.mount);
	}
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
	// NA-08: "Open data folder" (keyboard: the last control of the window) opens the folder with the default handler.
	const openedBefore = opened().length;
	wtype('-M', 'shift', '-k', 'Tab', '-m', 'shift');
	await sleep(300);
	wtype('-k', 'space');
	const folder = await until(() => opened().slice(openedBefore)[0], 15_000, 'the data folder at the recorder').catch(() => null);
	check('"Open data folder" opens the data folder with the default handler (the recorder)', [DATA, `file://${encodeURI(DATA)}`].includes(folder), folder ?? 'nothing opened');
	check('it did not restart the server', serverChildren(app.pid).length === 0);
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
	if (APPIMAGE) {
		// The kept server runs from the first launch's mount, which must outlive the app (D45).
		check("the first launch's AppImage mount stays while the kept server runs", appimageMounts().includes(first.mount) && exePath(server)?.startsWith(first.mount + '/'), first.mount);
	}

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
	if (APPIMAGE) {
		await until(() => appimageMounts().length === 0, 10_000, 'the AppImage mounts to go').catch(() => null);
		check('then both launches\' AppImage mounts are gone', appimageMounts().length === 0, appimageMounts().join(', '));
	}
}

function checkPublishFolder() {
	console.log(`\n# 0. ${APPIMAGE ? "The AppImage's contents" : 'The publish folder'} (Release, self-contained) and an environment without .NET`);
	if (APPIMAGE) {
		// NA-10: what an AppImage integration tool installs (the shell script did it in the private XDG folders).
		const entry = readFileSync(join(required('XDG_DATA_HOME'), 'applications', 'io.otomo.app.desktop'), 'utf8');
		check('the installed desktop entry is the AppImage\'s, starting the AppImage with the link (Exec=<file> %u)',
			entry.includes(`\nExec=${APPIMAGE} %u\n`) && entry.includes('\nMimeType=x-scheme-handler/otomo;\n') && entry.includes('\nX-AppImage-Version='));
		const icons = join(required('XDG_DATA_HOME'), 'icons', 'hicolor');
		check('its icon io.otomo.app is in the hicolor theme (SVG and 256 px PNG)',
			entry.includes('\nIcon=io.otomo.app\n') && existsSync(join(icons, 'scalable', 'apps', 'io.otomo.app.svg')) && existsSync(join(icons, '256x256', 'apps', 'io.otomo.app.png')));
	}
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

// --- NA-07: server profiles and pairing ----------------------------------------------------------------------------

/** gnome-keyring-daemon as the Secret Service on the private bus, its keyring in the private XDG_DATA_HOME. */
class Keyring {
	static async start() {
		const log = join(ARTIFACTS, 'keyring.log');
		const fd = openSync(log, 'a');
		const child = spawn('gnome-keyring-daemon', ['--foreground', '--unlock', '--components=secrets'], {
			stdio: ['pipe', fd, fd]
		});
		closeSync(fd);
		started.add(child.pid);
		// --unlock reads the login keyring's password from stdin: a random one, never written anywhere.
		child.stdin.end(randomBytes(24).toString('base64url'));
		const keyring = new Keyring(child);
		await until(() => keyring.exit !== null || keyring.onBus(), 15_000, 'the Secret Service on the private bus');
		if (keyring.exit !== null) throw new Error(`gnome-keyring-daemon exited (see ${log})`);
		return keyring;
	}

	constructor(child) {
		this.child = child;
		this.pid = child.pid;
		this.exit = null;
		child.on('exit', (code, signal) => (this.exit = { code, signal }));
	}

	onBus() {
		try {
			return execFileSync('busctl', ['--user', 'list', '--no-pager', '--acquired'], { encoding: 'utf8' }).includes('org.freedesktop.secrets');
		} catch {
			return false;
		}
	}

	async stop() {
		this.child.kill('SIGTERM');
		await until(() => this.exit !== null, 10_000, 'gnome-keyring-daemon to stop');
	}
}

/** The secret the app stored under <key>, or null; kept in memory. */
function secretLookup(key) {
	try {
		const value = execFileSync('secret-tool', ['lookup', 'key', key], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
		return value === '' ? null : value;
	} catch {
		return null;
	}
}

/**
 * A second otomo-server in server mode on 127.0.0.1 with its own data folder, and its owner (NA-07). `port` and
 * `setUp: false` start it again as a reset server: the same address, an empty data folder, no owner (D58).
 */
class RemoteServer {
	static async start({ port, setUp = true } = {}) {
		port ??= await freePort();
		mkdirSync(REMOTE_DATA, { recursive: true, mode: 0o700 });
		const log = join(ARTIFACTS, 'remote-server.log');
		const fd = openSync(log, 'a');
		const child = spawn(REMOTE_SERVER, ['--mode', 'server', '--data-dir', REMOTE_DATA, '--urls', `http://127.0.0.1:${port}`], {
			stdio: ['ignore', fd, fd]
		});
		closeSync(fd);
		started.add(child.pid);
		const server = new RemoteServer(child, port, log);
		await until(async () => server.exit !== null || (await healthy(port)), 120_000, 'the remote server');
		if (server.exit !== null) throw new Error(`the remote server exited (see ${log})`);
		if (setUp) await server.setUp();
		return server;
	}

	constructor(child, port, log) {
		this.child = child;
		this.pid = child.pid;
		this.port = port;
		this.url = `http://127.0.0.1:${port}`;
		this.logFile = log;
		this.exit = null;
		child.on('exit', (code, signal) => (this.exit = { code, signal }));
	}

	async request(method, path, { body, auth = true } = {}) {
		const headers = { 'X-Otomo-Client': 'native-test' };
		if (body !== undefined) headers['content-type'] = 'application/json';
		if (auth) headers.authorization = `Bearer ${this.token}`;
		const response = await fetch(this.url + path, {
			method,
			headers,
			body: body === undefined ? undefined : JSON.stringify(body),
			signal: AbortSignal.timeout(15_000)
		});
		const text = await response.text();
		if (!response.ok) throw new Error(`${method} ${path}: HTTP ${response.status} ${mask(text).slice(0, 200)}`);
		return text ? JSON.parse(text) : null;
	}

	/** The owner account and a device token for this test's own calls (the owner's "admin" device). */
	async setUp() {
		const password = randomBytes(18).toString('base64url');
		await this.request('POST', '/api/setup', { auth: false, body: { displayName: 'Pairing test', email: 'owner@example.com', password } });
		const device = await this.request('POST', '/api/auth/token', {
			auth: false,
			body: { email: 'owner@example.com', password, deviceName: 'native-test', platform: 'Linux' }
		});
		this.token = device.token;
		this.password = password;
		tokens.add(device.token);
	}

	/** A fresh pairing code (spec 03 §5.6), after confirming the password: pairing needs a fresh authentication (D56). */
	async pairingCode() {
		await this.request('POST', '/api/auth/confirm', { body: { password: this.password } });
		const pairing = await this.request('POST', '/api/devices/pairing');
		return pairing;
	}

	async devices() {
		return (await this.request('GET', '/api/devices')).items;
	}

	async revoke(deviceId) {
		await this.request('DELETE', `/api/devices/${deviceId}`);
	}

	async stop() {
		this.child.kill('SIGTERM');
		await until(() => this.exit !== null, 30_000, 'the remote server to stop');
	}

	/** Stops the server, deletes its data folder and starts it again on the same address, not set up (D58). */
	async reset() {
		await this.stop();
		rmSync(REMOTE_DATA, { recursive: true, force: true });
		return RemoteServer.start({ port: this.port, setUp: false });
	}
}

function preferences() {
	return existsSync(PREFERENCES_FILE) ? JSON.parse(readFileSync(PREFERENCES_FILE, 'utf8')) : {};
}

/** The stored profiles (preferences.json, key otomo.profiles). */
function storedProfiles() {
	const raw = preferences()['otomo.profiles'];
	return raw ? JSON.parse(raw) : null;
}

/** The connection the bridge gives the page; the token comes back into this process's memory only. */
async function connection(page) {
	const c = await page.evaluate(`window.__OTOMO_NATIVE__.invoke('getConnection')`);
	if (c.token) tokens.add(c.token);
	return c;
}

/** Calls a bridge method that does not reload the page; resolves { ok, value } or { ok: false, code, message }. */
function bridgeCall(page, method, args) {
	return page.evaluate(`window.__OTOMO_NATIVE__.invoke(${JSON.stringify(method)}, ${JSON.stringify(args)})
		.then(value => ({ ok: true, value }), e => ({ ok: false, code: e.code, message: e.message }))`, { timeoutMs: 60_000 });
}

/**
 * Calls a bridge method that switches the profile (and so reloads the page): the call is not awaited across the
 * reload. Resolves with the error if the call failed before a reload, else null.
 */
async function switchingCall(page, method, args) {
	await page.evaluate(`(window.__na07Pending = true, window.__na07Outcome = null,
		window.__OTOMO_NATIVE__.invoke(${JSON.stringify(method)}, ${JSON.stringify(args)})
			.then(() => (window.__na07Outcome = { ok: true }), e => (window.__na07Outcome = { ok: false, code: e.code, message: e.message })),
		true)`);
	const outcome = await page.waitFor(`window.__na07Pending !== true ? { reloaded: true } : (window.__na07Outcome && !window.__na07Outcome.ok ? window.__na07Outcome : false)`, {
		timeoutMs: 90_000,
		what: `${method} to switch the profile`
	});
	return outcome.reloaded ? null : outcome;
}

/** The CSP the app serves with the SPA's HTML (D38). */
function servedCsp(page) {
	return page.evaluate(`fetch('/', { cache: 'no-store' }).then(r => r.headers.get('content-security-policy'))`);
}

/** Whether the page may connect to <origin> (a CSP violation, not a network error, when it may not). */
function connectAllowed(page, origin) {
	return page.evaluate(`new Promise(resolve => {
		let violated = false;
		const onViolation = (e) => { if (e.violatedDirective.startsWith('connect-src')) violated = true; };
		document.addEventListener('securitypolicyviolation', onViolation);
		fetch(${JSON.stringify(origin + '/health/ready')}, { cache: 'no-store' })
			.then(r => ({ fetched: true, status: r.status }), () => ({ fetched: false }))
			.then(result => setTimeout(() => {
				document.removeEventListener('securitypolicyviolation', onViolation);
				resolve({ ...result, violated });
			}, 300));
	})`);
}

async function scenarioPairing() {
	console.log('\n# 6. Server profiles (NA-07): pair with a second server, switch, remove, revoke, no secure storage');
	if (!REMOTE_SERVER) throw new Error('OTOMO_TEST_REMOTE_SERVER is not set');
	const keyring = await Keyring.start();
	check('gnome-keyring-daemon serves the Secret Service on the private bus only', true, `pid ${keyring.pid}`);
	let remote = await RemoteServer.start();
	check('a second otomo-server runs in server mode on 127.0.0.1 with its own data folder', listeningPort(remote.pid) === remote.port, `${remote.url}, pid ${remote.pid}`);

	// --- pair from the app with a manual URL and code
	const app = await App.launch('pairing');
	const localServer = await app.server();
	await app.ready();
	let page = await app.inspector();
	await overviewConnected(page);
	const localPort = listeningPort(localServer);

	const wrong = await bridgeCall(page, 'addProfileByPairing', { url: remote.url, code: 'ZZZZ-ZZZZ', name: 'Remote test', allowPrivateHttp: false });
	check('a wrong code answers pairing_failed with the server\'s errorCode and status only', !wrong.ok && wrong.code === 'pairing_failed' && /\(HTTP 4\d\d\)\.$/.test(wrong.message), `${wrong.code}: ${wrong.message}`);
	check('nothing was stored for it', storedProfiles() === null || storedProfiles().profiles.length === 0);

	let pairing = await remote.pairingCode();
	const failed = await switchingCall(page, 'addProfileByPairing', { url: remote.url, code: pairing.code, name: 'Remote test', allowPrivateHttp: false });
	check('addProfileByPairing with the manual URL and code succeeds', failed === null, failed ? `${failed.code}: ${failed.message}` : '');
	await until(() => !alive(localServer), 30_000, 'the embedded server to stop after the switch');
	check('switching to the remote profile stops the embedded server (keep-running off)', serverChildren(app.pid).length === 0);
	await page.waitFor(`location.origin === 'app://0.0.0.1' && location.pathname === '/' && ${CONNECTED}`, { timeoutMs: 60_000, what: 'the overview on the remote server' });
	let conn = await connection(page);
	let stored = storedProfiles();
	const profile = stored?.profiles?.[0];
	check('getConnection returns the remote server, its profile and a device token',
		conn.baseUrl === remote.url && profile && conn.profileId === profile.id && /^otd_[A-Za-z0-9_-]{43}$/.test(conn.token ?? ''),
		`${conn.baseUrl} ${conn.profileId}`);
	check('SignalR is connected to the remote server (overview)', true);
	const csp = await servedCsp(page);
	const connectSrc = /connect-src ([^;]*)/.exec(csp ?? '')?.[1] ?? '';
	check('the CSP\'s connect-src names the remote server and not the embedded one', connectSrc.includes(remote.url) && !connectSrc.includes(`127.0.0.1:${localPort}`), connectSrc);
	const toLocal = await connectAllowed(page, `http://127.0.0.1:${localPort}`);
	const toRemote = await connectAllowed(page, remote.url);
	check('the page may connect to the remote server and is refused the old embedded origin', toRemote.fetched && !toRemote.violated && toLocal.violated, `remote ${JSON.stringify(toRemote)}, embedded ${JSON.stringify(toLocal)}`);
	const devices = await remote.devices();
	const appDevice = devices.find((d) => d.id === profile?.deviceId);
	check('the server lists the app as a Linux device', appDevice && appDevice.platform === 'Linux' && !appDevice.revokedAt, appDevice ? `"${appDevice.name}"` : 'not found');
	const tokenKey = `otomo.profile.${profile?.id}.token`;
	check('the device token is in the Secret Service under the profile\'s key', secretLookup(tokenKey) === conn.token);
	check('preferences.json is 0600 and holds the profile without a token', mode(PREFERENCES_FILE) === '600' && stored.active === profile.id && profile.kind === 'Remote' && profile.baseUrl === remote.url && ![...tokens].some((t) => readFileSync(PREFERENCES_FILE, 'utf8').includes(t)));
	app.screenshot('remote');
	let violations = cspViolations(page).filter((m) => !m.includes(`127.0.0.1:${localPort}`));
	check('no other CSP violation in the console', violations.length === 0, violations.slice(0, 3).join(' / '));

	// --- the next launch follows the last active profile
	app.closeWindow();
	await app.exited(35_000);
	const second = await App.launch('pairing-2');
	page = await second.inspector();
	await page.waitFor(`location.origin === 'app://0.0.0.1' && location.pathname === '/' && ${CONNECTED}`, { timeoutMs: 60_000, what: 'the overview on the remote server after a restart' });
	conn = await connection(page);
	check('the next launch opens the remote profile and starts no embedded server', conn.baseUrl === remote.url && conn.profileId === profile.id && serverChildren(second.pid).length === 0);

	// --- switch back to "local"
	const switched = await switchingCall(page, 'switchProfile', { profileId: 'local' });
	check('switchProfile("local") succeeds', switched === null, switched ? `${switched.code}: ${switched.message}` : '');
	const local2 = await second.server();
	await second.ready();
	await overviewConnected(page);
	conn = await connection(page);
	check('switching to "local" starts the embedded server and the SPA connects to it', conn.profileId === 'local' && conn.baseUrl === `http://127.0.0.1:${listeningPort(local2)}`, conn.baseUrl);
	check('preferences.json names "local" as active', storedProfiles().active === 'local');

	// --- remove the profile
	const removed = await bridgeCall(page, 'removeProfile', { profileId: profile.id });
	const listed = await bridgeCall(page, 'listProfiles', {});
	check('removeProfile removes it from the list', removed.ok && listed.ok && listed.value.length === 1 && listed.value[0].id === 'local', removed.ok ? JSON.stringify(listed.value?.map((p) => p.id)) : `${removed.code}: ${removed.message}`);
	check('its token is gone from the Secret Service', secretLookup(tokenKey) === null);
	const revokedOnRemove = (await remote.devices()).find((d) => d.id === profile.deviceId);
	check('removing revoked the device on the server', revokedOnRemove && revokedOnRemove.revokedAt, revokedOnRemove?.revokedAt ?? 'still active');
	check('preferences.json holds no remote profile', storedProfiles().profiles.length === 0);

	// --- revocation on the server sends the app to /connect
	pairing = await remote.pairingCode();
	const again = await switchingCall(page, 'addProfileByPairing', { url: remote.url, code: pairing.code, name: 'Remote test', allowPrivateHttp: false });
	check('pairing again succeeds', again === null, again ? `${again.code}: ${again.message}` : '');
	await page.waitFor(`location.pathname === '/' && ${CONNECTED}`, { timeoutMs: 60_000, what: 'the overview on the remote server' });
	conn = await connection(page);
	stored = storedProfiles();
	const repaired = stored.profiles[0];
	await remote.revoke(repaired.deviceId);
	await page.evaluate(`location.assign('/agents'), true`);
	await page.waitFor(`location.pathname === '/connect' && new URLSearchParams(location.search).get('reason') === 'unauthorized' && !!document.querySelector('[data-testid="connect-unauthorized"]')`, {
		timeoutMs: 60_000,
		what: '/connect?reason=unauthorized after the revocation'
	});
	const form = await page.evaluate(`({ url: document.getElementById('connect-url')?.value, name: document.getElementById('connect-name')?.value })`);
	check('revoking the device on the server sends the app to /connect, which offers to pair the same server again', form.url === remote.url && form.name === 'Remote test', JSON.stringify(form));
	check('the profile and its token are kept after the revocation', storedProfiles().profiles.length === 1 && secretLookup(`otomo.profile.${repaired.id}.token`) === conn.token);
	second.screenshot('unauthorized');

	pairing = await remote.pairingCode();
	const renewed = await switchingCall(page, 'addProfileByPairing', { url: remote.url, code: pairing.code, name: 'Remote test', allowPrivateHttp: false });
	await page.waitFor(`location.pathname === '/' && ${CONNECTED}`, { timeoutMs: 60_000, what: 'the overview after pairing again' });
	const renewedConn = await connection(page);
	const after = storedProfiles();
	check('pairing again from /connect keeps the profile and replaces its token', renewed === null && after.profiles.length === 1 && after.profiles[0].id === repaired.id && renewedConn.token !== conn.token && secretLookup(`otomo.profile.${repaired.id}.token`) === renewedConn.token);

	// --- a reset server (D58): the remote profile's server answers needsSetup; the app goes to /connect, not /setup
	remote = await remote.reset();
	const meta = await remote.request('GET', '/api/meta', { auth: false });
	check('the reset server runs on the same address and needs setup', meta?.needsSetup === true && listeningPort(remote.pid) === remote.port, remote.url);
	for (const route of ['/agents', '/setup']) {
		// A marker on the old page tells a fresh load apart from it (the hub's 401 may have moved the old page already).
		await page.evaluate(`window.__otomoBeforeReset = true, location.assign('${route}'), true`);
		await page.waitFor(`!window.__otomoBeforeReset && location.pathname === '/connect' && new URLSearchParams(location.search).get('reason') === 'unauthorized' && !!document.querySelector('[data-testid="connect-unauthorized"]')`, {
			timeoutMs: 60_000,
			what: `/connect?reason=unauthorized after opening ${route} on the reset server`
		});
		const resetForm = await page.evaluate(`({ url: document.getElementById('connect-url')?.value, name: document.getElementById('connect-name')?.value })`);
		check(`opening ${route} on a reset server goes to /connect with the form filled in, not to /setup`, resetForm.url === remote.url && resetForm.name === 'Remote test', JSON.stringify(resetForm));
	}
	check('the profile and its token are kept on a reset server', storedProfiles().profiles.length === 1 && storedProfiles().profiles[0].id === repaired.id && secretLookup(`otomo.profile.${repaired.id}.token`) === renewedConn.token);
	second.screenshot('reset-server');

	// Set up in a browser (here: by API), then pair again with a new code.
	await remote.setUp();
	pairing = await remote.pairingCode();
	const afterReset = await switchingCall(page, 'addProfileByPairing', { url: remote.url, code: pairing.code, name: 'Remote test', allowPrivateHttp: false });
	await page.waitFor(`location.pathname === '/' && ${CONNECTED}`, { timeoutMs: 60_000, what: 'the overview after pairing with the set-up server' });
	const resetConn = await connection(page);
	check('after setup, pairing again from /connect keeps the profile and opens the server', afterReset === null && storedProfiles().profiles.length === 1 && storedProfiles().profiles[0].id === repaired.id && resetConn.baseUrl === remote.url && resetConn.token !== renewedConn.token, afterReset ? `${afterReset.code}: ${afterReset.message}` : '');

	// --- without a Secret Service: the remote profile cannot open, the desktop falls back to "local"; no pairing
	second.closeWindow();
	await second.exited(35_000);
	await keyring.stop();
	const third = await App.launch('pairing-3');
	await third.server();
	await third.ready();
	page = await third.inspector();
	await overviewConnected(page);
	conn = await connection(page);
	check('without a Secret Service the next launch falls back to "local"', conn.profileId === 'local' && /device token of the last active server profile .* could not be read/.test(third.log()));
	pairing = await remote.pairingCode();
	const refused = await bridgeCall(page, 'addProfileByPairing', { url: remote.url, code: pairing.code, name: 'No storage', allowPrivateHttp: false });
	check('pairing without a Secret Service answers unsupported and never falls back to a file', !refused.ok && refused.code === 'unsupported' && storedProfiles().profiles.length === 1, `${refused.code}: ${refused.message}`);
	const stillUsable = (await remote.devices()).filter((d) => !d.revokedAt && d.name !== 'native-test');
	check('the server keeps only the one paired device active', stillUsable.length === 1, stillUsable.map((d) => d.name).join(', '));
	third.closeWindow();
	await third.exited(35_000);
	await remote.stop();
	check('the remote server stopped', !alive(remote.pid));
}

// --- NA-08: notifications, deep links, opening outside the app, file dialogs ----------------------------------------

/** The notification stand-in (scripts/native-linux/notification-server.py) on the private bus. */
class NotificationServer {
	static async start() {
		if (!NOTIFICATION_SERVER) throw new Error('OTOMO_TEST_NOTIFICATION_SERVER is not set');
		const log = join(ARTIFACTS, 'notification-server.log');
		const fd = openSync(log, 'a');
		const child = spawn('python3', ['-I', NOTIFICATION_SERVER, NOTIFICATIONS_FILE, WORK], { stdio: ['ignore', fd, fd] });
		closeSync(fd);
		started.add(child.pid);
		const server = new NotificationServer(child);
		await until(() => server.exit !== null || server.onBus(), 15_000, 'the notification stand-in on the private bus');
		if (server.exit !== null) throw new Error(`the notification stand-in exited (see ${log})`);
		return server;
	}

	constructor(child) {
		this.child = child;
		this.pid = child.pid;
		this.exit = null;
		child.on('exit', (code, signal) => (this.exit = { code, signal }));
	}

	onBus() {
		try {
			return execFileSync('busctl', ['--user', 'list', '--no-pager', '--acquired'], { encoding: 'utf8' }).includes('org.freedesktop.Notifications');
		} catch {
			return false;
		}
	}

	/** What the stand-in was sent, in order. */
	records() {
		if (!existsSync(NOTIFICATIONS_FILE)) return [];
		return readFileSync(NOTIFICATIONS_FILE, 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l));
	}

	/** What a notification server does when the user clicks notification <id>: ActionInvoked(id, "default"). */
	click(id) {
		execFileSync('busctl', ['--user', 'call', 'org.freedesktop.Notifications', '/org/freedesktop/Notifications',
			'io.otomo.Test.Notifications', 'Click', 'us', String(id), 'default']);
	}

	async stop() {
		this.child.kill('SIGTERM');
		await until(() => this.exit !== null, 10_000, 'the notification stand-in to stop');
	}
}

/** What the app asked the default handlers to open (the recorder stand-in), in order. */
function opened() {
	return existsSync(OPENED_FILE) ? readFileSync(OPENED_FILE, 'utf8').split('\n').filter(Boolean) : [];
}

/**
 * Types into the focused window of the headless session (wtype's arguments). The session has no keyboard of its own
 * (WLR_LIBINPUT_NO_DEVICES): each wtype adds a virtual one, and GTK would lose the first key while it appears; the
 * pause first avoids that. {@link Keyboard} keeps one keyboard present throughout.
 */
function wtype(...args) {
	execFileSync('wtype', ['-s', '150', ...args], { stdio: 'ignore', timeout: 15_000 });
}

/**
 * Replaces the text of the focused entry with <text>: Home, then Shift+End selects all of it, and typing replaces the
 * selection. Not Ctrl+A: GTK 4.14's file dialog prefills its location entry with the selected item and keeps it
 * ("published/" + the typed path), where newer GTK selects it.
 */
async function replaceText(text) {
	wtype('-k', 'Home', '-M', 'shift', '-k', 'End', '-m', 'shift');
	await sleep(300);
	wtype(text);
}

/**
 * An idle virtual keyboard for the whole run (a wtype that only sleeps). Without any keyboard on the seat GTK treats
 * the window as inactive between wtype calls, so the page would lose focus whenever one ends.
 */
function startKeyboard() {
	const child = spawn('wtype', ['-s', String(2 * 60 * 60 * 1000)], { stdio: 'ignore' });
	started.add(child.pid);
	return child;
}

/** Whether a window titled <title> is open in the headless session. */
function windowOpen(title) {
	const tree = JSON.parse(execFileSync('swaymsg', ['-t', 'get_tree', '-r'], { encoding: 'utf8' }));
	const walk = (node) => node.name === title || [...(node.nodes ?? []), ...(node.floating_nodes ?? [])].some(walk);
	return walk(tree);
}

/** Presses Escape in every window titled <title> that opens until stop() is called. */
function dismissDialogs(title) {
	let running = true;
	const loop = (async () => {
		while (running) {
			if (windowOpen(title)) {
				await sleep(500);
				wtype('-k', 'Escape');
			}
			await sleep(300);
		}
	})();
	return { stop: () => ((running = false), loop) };
}

/** Starts the app's launcher with <args> and waits for it to end (a link for a running instance). */
function runLauncher(args) {
	const startedAt = Date.now();
	const result = spawnSync(APP, args, { encoding: 'utf8', timeout: 30_000, killSignal: 'SIGKILL' });
	return { status: result.status, stderr: mask(result.stderr ?? ''), seconds: (Date.now() - startedAt) / 1000 };
}

/** The pairing form of /connect, read in the page. */
function pairingForm(page) {
	return page.evaluate(`({ path: location.pathname, search: location.search,
		url: document.getElementById('connect-url')?.value, code: document.getElementById('connect-code')?.value,
		name: document.getElementById('connect-name')?.value })`);
}

const FILLED_FROM_LINK = `location.pathname === '/connect' && document.getElementById('connect-url')?.value === 'https://otomo.example.com'`;

/** Starts a bridge call that waits for a dialog; its outcome lands in window[<key>]. */
function startCall(page, key, method, args) {
	return page.evaluate(`(window.${key} = null, window.__OTOMO_NATIVE__.invoke(${JSON.stringify(method)}, ${JSON.stringify(args)})
		.then(value => (window.${key} = { ok: true, value }), e => (window.${key} = { ok: false, code: e.code, message: e.message })), true)`);
}

function shareFolders() {
	return readdirSync(tmpdir()).filter((n) => n.startsWith('otomo-share-'));
}

async function scenarioIntegrations(notifications) {
	console.log('\n# 8. Integrations (NA-08): notifications, deep links, opening outside the app, file dialogs');
	const app = await App.launch('integrations');
	await app.server();
	await app.ready();
	const page = await app.inspector();
	await overviewConnected(page);

	// --- the SPA notifies only while the window has no focus: WebKitGTK must report that
	const atStart = await page.evaluate('document.hasFocus()');
	execFileSync('swaymsg', ['workspace', 'na08-away'], { stdio: 'ignore' });
	const blurred = await page.waitFor('!document.hasFocus()', { timeoutMs: 10_000, what: 'the page to lose focus' }).then(() => true, () => false);
	execFileSync('swaymsg', ['workspace', '1'], { stdio: 'ignore' });
	const focused = await page.waitFor('document.hasFocus()', { timeoutMs: 10_000, what: 'the page to get focus back' }).then(() => true, () => false);
	check('the page has focus at the start, loses it while the window is on another workspace and has it again after', atStart && blurred && focused, `hasFocus(): start ${atStart}, away ${!blurred}, back ${focused}`);

	// --- notify, then a click opens the route
	const before = notifications.records().length;
	const sent = await bridgeCall(page, 'notify', { title: 'Approval needed', body: 'NA-08 headless test', route: '/inbox' });
	const record = await until(() => notifications.records().slice(before).find((r) => r.summary === 'Approval needed'), 15_000, 'the notification at the stand-in').catch(() => null);
	check('notify reaches the notification server through GLib with title, body, app and a click action',
		sent.ok && record && record.body === 'NA-08 headless test' && record.actions.includes('default') && record.hints['desktop-entry'] === 'io.otomo.app',
		record ? `app "${record.appName}", actions ${JSON.stringify(record.actions)}, hints ${JSON.stringify(record.hints)}` : sent.ok ? 'not received' : `${sent.code}: ${sent.message}`);
	const again = await bridgeCall(page, 'notify', { title: 'Approval needed', body: 'the same route again', route: '/inbox' });
	const replaced = await until(() => notifications.records().slice(before).find((r) => r.body === 'the same route again'), 15_000, 'the second notification').catch(() => null);
	check('a second notification for the same route replaces the first', again.ok && replaced && replaced.replacesId === record?.id, replaced ? `replaces ${replaced.replacesId}` : 'not received');
	await page.evaluate(`location.assign('/agents'), true`);
	await page.waitFor(`location.pathname === '/agents'`, { what: '/agents' });
	await sleep(1000);
	notifications.click(replaced?.id ?? record?.id ?? 0);
	const clicked = await page.waitFor(`location.pathname === '/inbox'`, { timeoutMs: 15_000, what: 'the route of the clicked notification' }).then(() => true, () => false);
	check('clicking the notification opens its route in the SPA', clicked);

	// --- otomo:// links to the running app
	const forwarded = runLauncher(['otomo://open?route=%2Fagents']);
	const followed = await page.waitFor(`location.pathname === '/agents'`, { timeoutMs: 15_000, what: '/agents from the link' }).then(() => true, () => false);
	check('a second launch with otomo://open hands the link to the running app and ends', forwarded.status === 0 && followed && forwarded.seconds < 15, `exit ${forwarded.status} after ${forwarded.seconds.toFixed(1)} s`);
	const profilesBefore = JSON.stringify(storedProfiles());
	execFileSync('gio', ['open', PAIR_LINK], { stdio: 'ignore', timeout: 30_000 });
	const paired = await page.waitFor(FILLED_FROM_LINK, { timeoutMs: 20_000, what: '/connect filled in from the pairing link' }).then(() => true, () => false);
	const form = await pairingForm(page);
	check('gio open otomo://pair (the desktop entry) opens /connect with the server and code filled in',
		paired && form.code === 'K7QP-M3XD' && form.name === 'otomo.example.com', JSON.stringify(form));
	check('the pairing link pairs nothing by itself and leaves no ?pair= in the address', !form.search.includes('pair=') && JSON.stringify(storedProfiles()) === profilesBefore, form.search);
	app.screenshot('pair-link');
	const refused = runLauncher(['otomo://open?route=%2F%2Fevil.example']);
	await sleep(1500);
	const still = await page.evaluate('location.pathname');
	check('a link the app refuses is not sent (exit 2) and the page stays', refused.status === 2 && still === '/connect', `exit ${refused.status}, ${still}`);
	check('the launcher started no second server', serverChildren(app.pid).length === 1);

	// --- opening outside the app: the recorder stands in for the browser and the mail program
	await page.evaluate(`location.assign('/'), true`);
	await overviewConnected(page);
	const openedBefore = opened().length;
	const web = await bridgeCall(page, 'openExternal', { url: 'https://example.com/na08?x=1' });
	const mail = await bridgeCall(page, 'openExternal', { url: 'mailto:someone@example.com?subject=na08' });
	await page.evaluate(`(() => { const a = document.createElement('a'); a.id = 'na08-link'; a.href = 'https://example.org/na08-link';
		a.target = '_blank'; a.rel = 'noopener'; a.textContent = 'link'; document.body.append(a); a.focus(); return true; })()`);
	wtype('-k', 'Return');
	const urls = await until(() => { const o = opened().slice(openedBefore); return o.length >= 3 && o; }, 15_000, 'three URLs at the recorder').catch(() => opened().slice(openedBefore));
	check('openExternal (https, mailto) and a link to another site go to the default handlers',
		web.ok && mail.ok && urls.includes('https://example.com/na08?x=1') && urls.includes('mailto:someone@example.com?subject=na08') && urls.includes('https://example.org/na08-link'),
		JSON.stringify(urls));
	await page.evaluate(`document.getElementById('na08-link')?.remove(), true`);
	const javascript = await bridgeCall(page, 'openExternal', { url: 'file:///etc/passwd' });
	check('openExternal refuses a file: URL and the recorder gets nothing more', !javascript.ok && javascript.code === 'invalid_argument' && opened().length === openedBefore + urls.length);

	// --- a file pick through the GTK file dialog (typed with wtype), uploaded to the active server
	const uploadDir = join(WORK, 'upload');
	mkdirSync(uploadDir, { recursive: true });
	const content = `NA-08 upload ${randomBytes(8).toString('hex')}\n`;
	const uploadPath = join(uploadDir, 'na08-upload.txt');
	writeFileSync(uploadPath, content);
	await startCall(page, '__na08Pick', 'pickAndUploadFiles', { multiple: false, accept: ['.txt'] });
	const dialogShown = await until(() => windowOpen('Attach a file'), 15_000, 'the file dialog').then(() => true, () => false);
	await sleep(800);
	app.screenshot('file-dialog');
	wtype('-M', 'ctrl', 'l', '-m', 'ctrl');
	// The location entry can take a moment to appear (WebKit and GTK render in software without a GPU).
	await sleep(1500);
	await replaceText(uploadPath);
	await sleep(500);
	wtype('-k', 'Return');
	const pick = await page.waitFor('window.__na08Pick', { timeoutMs: 60_000, what: 'the picked file to upload' }).catch(() => null);
	const file = pick?.ok ? pick.value[0] : null;
	check('pickAndUploadFiles opens the GTK file dialog; the typed path is picked and uploaded',
		dialogShown && pick?.ok && pick.value.length === 1 && file.fileName === 'na08-upload.txt' && file.sizeBytes === Buffer.byteLength(content),
		pick ? (pick.ok ? JSON.stringify(pick.value.map((f) => [f.fileName, f.sizeBytes])) : `${pick.code}: ${pick.message}`) : `dialog ${dialogShown}, no answer`);
	let conn = null;
	if (file) {
		conn = await connection(page);
		const response = await fetch(`${conn.baseUrl}/api/files/${file.id}?download=true`, {
			headers: { authorization: `Bearer ${conn.token}`, 'X-Otomo-Client': 'native-test' }
		});
		check('the active profile\'s server has the file with its content', response.ok && (await response.text()) === content, `HTTP ${response.status}`);
	}
	await sleep(500);
	check('no file dialog is left open', !windowOpen('Attach a file'));

	// --- dismissing the dialog resolves with no files
	await startCall(page, '__na08Cancel', 'pickAndUploadFiles', { multiple: true, accept: null });
	await until(() => windowOpen('Attach files'), 15_000, 'the file dialog').catch(() => null);
	await sleep(800);
	wtype('-k', 'Escape');
	const cancelled = await page.waitFor('window.__na08Cancel', { timeoutMs: 30_000, what: 'the dismissed dialog' }).catch(() => null);
	check('dismissing the file dialog resolves with no files', cancelled?.ok && cancelled.value.length === 0, JSON.stringify(cancelled));

	// --- share a file: downloaded from the server, saved where the Save dialog says (Linux has no share sheet)
	if (file) {
		const savedPath = join(WORK, 'saved', 'na08-copy.txt');
		mkdirSync(join(WORK, 'saved'), { recursive: true });
		const foldersBefore = shareFolders();
		await startCall(page, '__na08Share', 'share', { title: null, text: null, url: null, fileId: file.id });
		const saveShown = await until(() => windowOpen('Save a copy'), 30_000, 'the Save dialog').then(() => true, () => false);
		await sleep(800);
		app.screenshot('save-dialog');
		await replaceText(savedPath);
		await sleep(500);
		wtype('-k', 'Return');
		const shared = await page.waitFor('window.__na08Share', { timeoutMs: 30_000, what: 'the share to finish' }).catch(() => null);
		check('share with a fileId downloads the file and saves it through the Save dialog',
			saveShown && shared?.ok && existsSync(savedPath) && readFileSync(savedPath, 'utf8') === content,
			shared ? (shared.ok ? savedPath : `${shared.code}: ${shared.message}`) : `dialog ${saveShown}, no answer`);
		const leftover = shareFolders().filter((n) => !foldersBefore.includes(n));
		check('the downloaded copy is deleted afterwards', leftover.length === 0, leftover.join(', '));
	}
	const missing = await bridgeCall(page, 'share', { title: null, text: null, url: null, fileId: '00000000-0000-7000-8000-000000000000' });
	check('sharing a file the server does not have answers not_found, without a token in the message',
		!missing.ok && missing.code === 'not_found' && ![...tokens].some((t) => (missing.message ?? '').includes(t)), `${missing.code}: ${missing.message}`);

	app.closeWindow();
	await app.exited(35_000);
}

async function scenarioLaunchLinks() {
	console.log('\n# 9. otomo:// links as the launch argument (NA-08)');
	const open = await App.launch('link-open', APP, ['otomo://open?route=%2Fagents']);
	await open.server();
	await open.ready();
	let page = await open.inspector();
	const arrived = await page.waitFor(`location.origin === 'app://0.0.0.1' && location.pathname === '/agents'`, { timeoutMs: 60_000, what: '/agents from the launch link' }).then(() => true, () => false);
	check('launched with otomo://open, the app starts and opens the route once the page has loaded', arrived, await page.evaluate('location.pathname'));
	open.closeWindow();
	await open.exited(35_000);

	const profilesBefore = JSON.stringify(storedProfiles());
	const pair = await App.launch('link-pair', APP, [PAIR_LINK]);
	await pair.server();
	await pair.ready();
	page = await pair.inspector();
	const filled = await page.waitFor(FILLED_FROM_LINK, { timeoutMs: 60_000, what: '/connect filled in from the launch link' }).then(() => true, () => false);
	const form = await pairingForm(page);
	check('launched with otomo://pair, the app opens /connect filled in and pairs nothing',
		filled && form.code === 'K7QP-M3XD' && JSON.stringify(storedProfiles()) === profilesBefore, JSON.stringify(form));
	pair.screenshot('launch-pair');
	pair.closeWindow();
	await pair.exited(35_000);
}

/** A request to the server from inside the page, with the bridge's connection, so the token never leaves the page (D73's scenario). */
function pageApi(page, method, path, body) {
	return page.evaluate(`window.__OTOMO_NATIVE__.invoke('getConnection').then(async (c) => {
		const headers = { 'X-Otomo-Client': 'native', Authorization: 'Bearer ' + c.token, 'Content-Type': 'application/json' };
		const send = (m, p, b, extra = {}) => fetch(c.baseUrl + p, { method: m, headers: { ...headers, ...extra }, body: b === undefined ? undefined : JSON.stringify(b) });
		const body = ${JSON.stringify(body ?? null)};
		let extra = {};
		if (${JSON.stringify(method)} === 'PUT') {
			const target = ${JSON.stringify(path)}.replace(/\\/files$/, '');
			const current = await send('GET', target);
			extra = { 'If-Match': current.headers.get('etag') ?? '' };
		}
		const response = await send(${JSON.stringify(method)}, ${JSON.stringify(path)}, body ?? undefined, extra);
		const text = await response.text();
		return { status: response.status, body: text ? JSON.parse(text) : null };
	})`);
}

async function scenarioHomeScriptBlocks() {
	console.log('\n# 12. A home script block (spec 26 HD-08, D73): loaded from the frame route, only its scopes, no network');
	const app = await App.launch('home');
	await app.server();
	await app.ready();
	const page = await app.inspector();
	await overviewConnected(page);
	const packs = await pageApi(page, 'GET', '/api/home/packs');
	const local = packs.body.items.find((p) => p.key === 'local/local');
	const probe = `otomo.on('init', async (m) => {
		const out = { scopes: Object.keys(m.data).sort(), instance: m.instanceId };
		try { await fetch('https://example.com/'); out.fetch = 'allowed'; } catch { out.fetch = 'blocked'; }
		try { await otomo.intent('openUrl', { url: 'https://example.com' }); out.openUrl = 'allowed'; } catch (e) { out.openUrl = e.message; }
		await otomo.storage.set(out);
	});
	otomo.ready();`;
	const written = await pageApi(page, 'PUT', `/api/home/packs/${local.id}/files`, {
		changeNote: 'native test',
		files: {
			'blocks/probe/block.json': JSON.stringify({ title: 'Probe', entry: 'index.html', data: ['user', 'now'], intents: ['navigate'], storage: true }),
			'blocks/probe/index.html': '<!doctype html><html><head></head><body><p>probe</p><script src="probe.js"></script></body></html>',
			'blocks/probe/probe.js': probe,
			'designs/native-script.json': JSON.stringify({ title: 'Native script', layout: { kind: 'grid', blocks: [{ id: 'probe', type: 'script:probe', x: 0, y: 0, w: 12, h: 4 }] } })
		}
	});
	check('the local pack takes a script block and a design that uses it', written.status === 200, `status ${written.status}`);
	const chose = await pageApi(page, 'PUT', '/api/preferences/home', { designId: 'local/local#native-script', phoneDesignId: null, kiosk: { hideRail: false } });
	check('the home preference chooses the design', chose.status === 200, `status ${chose.status}`);
	await page.evaluate(`location.assign('/'), true`);
	const ready = await page.waitFor(`document.querySelector('[data-testid="home-script"]')?.dataset.state === 'ready'`, { timeoutMs: 60_000, what: 'the script block ready' }).then(() => true, () => false);
	const src = await page.evaluate(`document.querySelector('[data-testid="home-script-frame"]')?.getAttribute('src') ?? ''`);
	const fromRoute = src.startsWith(`/_frame/api/home/blocks/${local.id}/`) && src.endsWith('/probe/frame');
	// The probe's own fetch is refused by the frame's policy; any other violation is a failure.
	const violations = cspViolations(page).filter((m) => !m.includes('https://example.com/'));
	check('the block loads from the frame route (fetched by the host with the token), runs its scripts and says ready',
		ready && fromRoute && violations.length === 0, `ready ${ready}, src ${src}${violations.length ? `; ${violations.slice(0, 2).join(' / ')}` : ''}`);
	const instance = encodeURIComponent('local/local#native-script/probe');
	let stored = null;
	await until(async () => (stored = (await pageApi(page, 'GET', `/api/home/block-storage?instance=${instance}`)).body?.value), 30_000, 'the probe\'s report in block storage').catch(() => {});
	check('it got only its declared scopes, fetch failed, and the undeclared openUrl was refused',
		stored && JSON.stringify(stored.scopes) === '["now","user"]' && stored.fetch === 'blocked' && stored.openUrl === 'intent_not_declared' && stored.instance === 'local/local#native-script/probe',
		JSON.stringify(stored));
	app.screenshot('home-script');
	await pageApi(page, 'PUT', '/api/preferences/home', { designId: null, phoneDesignId: null, kiosk: { hideRail: false } });
	await pageApi(page, 'PUT', `/api/home/block-storage?instance=${instance}`, { value: null });
	app.closeWindow();
	await app.exited(35_000);
}

/** Every file under <folder>, recursively. */
/** The network events of <page> after <since> of <kind>, whose text matches <pattern>. */
function networkAfter(page, since, kind, pattern) {
	return page.network.filter((e) => e.at >= since && e.kind === kind && pattern.test(e.text));
}

async function scenarioResume() {
	console.log('\n# 10. Resume (NA-09): the window on another workspace; a stalled server and the refetch after the resync');
	const app = await App.launch('resume');
	const server = await app.server();
	await app.ready();
	readToken(); // for the token scan
	const page = await app.inspector();
	await overviewConnected(page);
	await page.enableNetwork();
	await page.evaluate(`window.__na09NoReload = true; window.__na09Visibility = [];
		document.addEventListener('visibilitychange', () => window.__na09Visibility.push(document.visibilityState)); true`);

	// --- The SPA's resume path starts from visibilitychange (the GTK4 backend raises no Window.Stopped/Resumed, D43).
	// Whether WebKitGTK reports a window that is not shown as hidden is recorded; the checks of the path run only if it
	// does, since the page is never made to look hidden.
	execFileSync('swaymsg', ['workspace', 'na09-away'], { stdio: 'ignore' });
	const hidden = await page.waitFor(`document.visibilityState === 'hidden'`, { timeoutMs: 10_000, what: 'the page to be hidden' }).then(() => true, () => false);
	await sleep(hidden ? 35_000 : 0);
	const back = Date.now();
	execFileSync('swaymsg', ['workspace', '1'], { stdio: 'ignore' });
	await page.waitFor('document.hasFocus()', { timeoutMs: 10_000, what: 'the page to get focus back' }).catch(() => null);
	if (hidden) {
		await sleep(8_000);
		const probe = networkAfter(page, back, 'frame', /"target":"SetPresence"/);
		const sockets = networkAfter(page, back, 'socket', /\/hubs\/events/);
		// Two calls: the presence sent again on becoming visible, and the check of the connection.
		check('after 35 s hidden the SPA checks its connection (SetPresence) and keeps it when it answers',
			probe.length >= 2 && sockets.length === 0 && (await page.evaluate(CONNECTED)),
			`${probe.length} SetPresence call(s), ${sockets.length} new WebSocket(s)`);
	} else {
		const events = await page.evaluate('JSON.stringify(window.__na09Visibility)');
		console.log(`note  WebKitGTK kept the page visible with its window on another workspace (visibilitychange: ${events}); the resume checks need a page that is hidden, skipped`);
	}

	// --- A stalled server: SignalR's own timeout (30 s) drops the connection; once the server answers again the hub
	// reconnects, resubscribes and resyncs, and the app layout refetches every query (D44), not only the overview's.
	const quietFrom = Date.now();
	await sleep(5_000);
	const quiet = networkAfter(page, quietFrom, 'request', /\/api\//).length;
	const stalledAt = Date.now();
	let dropped = null;
	process.kill(server, 'SIGSTOP');
	try {
		dropped = await page.waitFor(`!(${CONNECTED})`, { timeoutMs: 60_000, what: 'SignalR to notice the stalled server' }).then(() => (Date.now() - stalledAt) / 1000, () => null);
		await sleep(2_000);
	} finally {
		process.kill(server, 'SIGCONT');
	}
	const resumedAt = Date.now();
	const reconnected = await page.waitFor(CONNECTED, { timeoutMs: 60_000, what: 'SignalR connected again' }).then(() => true, () => false);
	const connectedIn = (Date.now() - resumedAt) / 1000;
	await sleep(3_000);
	const sockets = networkAfter(page, stalledAt, 'socket', /\/hubs\/events/);
	const paths = [...new Set(networkAfter(page, resumedAt, 'request', /\/api\//).map((e) => e.text.replace(/^(\S+ )https?:\/\/[^/]+/, '$1').replace(/\?.*/, '')))];
	check('a stalled server: SignalR drops the connection after its timeout and reconnects once the server answers, without a reload',
		dropped !== null && reconnected && sockets.length > 0 && (await page.evaluate('window.__na09NoReload === true')),
		`dropped ${dropped === null ? 'never' : `${dropped.toFixed(0)} s after the stall began`}, connected ${connectedIn.toFixed(1)} s after it ended, ${sockets.length} new WebSocket(s)`);
	check('the resync refetches every query, the preferences too (none in the 5 s before the stall)',
		quiet === 0 && paths.some((p) => p.startsWith('GET /api/preferences/')) && paths.some((p) => p.startsWith('GET /api/notifications')),
		`${quiet} request(s) before; after: ${paths.join(', ')}`);
	check('the server was not restarted (it was only stalled)', serverChildren(app.pid).length === 1 && serverChildren(app.pid)[0] === server);
	const violations = cspViolations(page);
	check('no CSP violation in the console', violations.length === 0, violations.slice(0, 3).join(' / '));

	app.closeWindow();
	await app.exited(35_000);
}

// --- NA-11: other devices connect over a private network ----------------------------------------------------------

// The shell script runs this phase in a private network namespace (unshare): a "LAN" interface lan0 with 10.77.0.1/24
// and a default route, and a "Tailscale" interface ts-test0 with 100.100.77.1. Nothing outside the namespace can
// reach what the app binds there.
const LAN = '10.77.0.1';
const TAILSCALE = '100.100.77.1';
const SHARED_PORT = 5280;

/** The addresses <pid> listens on (`ss`, in this network namespace). */
function listenAddresses(pid) {
	const out = execFileSync('ss', ['-Hltnp'], { encoding: 'utf8' });
	return out.split('\n').filter((l) => l.includes(`pid=${pid},`)).map((l) => l.trim().split(/\s+/)[3]);
}

/** The command-line value after <flag> of <pid>, or null. */
function argAfter(pid, flag) {
	const args = cmdline(pid);
	const i = args.indexOf(flag);
	return i >= 0 ? (args[i + 1] ?? null) : null;
}

/** An HTTP call from this process ("the phone" when it goes to a LAN address): { status, json } or { status: 0, error }. */
async function call(url, { method = 'GET', token, body, headers = {} } = {}) {
	const h = { 'X-Otomo-Client': 'native-test', ...headers };
	if (token) h.authorization = `Bearer ${token}`;
	if (body !== undefined) h['content-type'] = 'application/json';
	try {
		const response = await fetch(url, { method, headers: h, body: body === undefined ? undefined : JSON.stringify(body), signal: AbortSignal.timeout(10_000) });
		const text = await response.text();
		let json = null;
		try {
			json = JSON.parse(text);
		} catch {
			// not JSON
		}
		return { status: response.status, json };
	} catch (e) {
		return { status: 0, error: e.cause?.code ?? e.message };
	}
}

/** Connects to the events hub at <origin> with <token> and finishes SignalR's handshake: 'ok' or what went wrong. */
async function hubConnects(origin, token) {
	const negotiated = await call(`${origin}/hubs/events/negotiate?negotiateVersion=1`, { method: 'POST', token });
	if (negotiated.status !== 200) return `negotiate: HTTP ${negotiated.status}`;
	const id = negotiated.json.connectionToken ?? negotiated.json.connectionId;
	const ws = new WebSocket(`${origin.replace(/^http/, 'ws')}/hubs/events?id=${encodeURIComponent(id)}&access_token=${encodeURIComponent(token)}`);
	return new Promise((resolve) => {
		const timer = setTimeout(() => (ws.close(), resolve('no handshake in 10 s')), 10_000);
		ws.onopen = () => ws.send('{"protocol":"json","version":1}\u001e');
		ws.onmessage = (e) => {
			clearTimeout(timer);
			ws.close();
			resolve(String(e.data).startsWith('{}') ? 'ok' : `handshake: ${mask(String(e.data).slice(0, 80))}`);
		};
		ws.onerror = () => (clearTimeout(timer), resolve('WebSocket error'));
	});
}

/** Sets an input of the page the way typing does (Svelte's bind:value listens to input events). */
function fill(page, selector, value) {
	return page.evaluate(`(() => {
		const el = document.querySelector(${JSON.stringify(selector)});
		Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(el, ${JSON.stringify(value)});
		el.dispatchEvent(new Event('input', { bubbles: true }));
		return true;
	})()`);
}

function click(page, selector) {
	return page.evaluate(`(document.querySelector(${JSON.stringify(selector)}).click(), true)`);
}

const SHARING_STATUS = `document.querySelector('[data-testid="desktop-sharing-status"]')?.textContent ?? ''`;

async function openDesktopSettings(page) {
	// The old page is marked, so the wait below sees only the new one (it may be on the same route).
	await page.evaluate(`(window.__na11Old = true, location.assign('/settings/device'), true)`);
	await page.waitFor(`window.__na11Old !== true && location.pathname === '/settings/device' && !!document.querySelector('[data-testid="desktop-server-settings"]')`, {
		timeoutMs: 60_000,
		what: 'Settings → This device with the desktop server settings'
	});
}

function readSettings() {
	return JSON.parse(readFileSync(SETTINGS_FILE, 'utf8'));
}

/**
 * The QR code on screen, read back with zbarimg from a screenshot, or null without zbarimg. Up to 10 screenshots a
 * second apart: without a GPU (WebKit renders in software) the dialog can take seconds to reach the screen.
 */
async function scanQrCode(app) {
	const shot = join(ARTIFACTS, `${app.name}-pair.png`);
	let text = '';
	for (let attempt = 0; attempt < 10; attempt++) {
		if (attempt > 0) await sleep(1000);
		app.screenshot('pair');
		const result = spawnSync('zbarimg', ['--quiet', '--raw', shot], { encoding: 'utf8' });
		if (result.error) return null;
		text = result.stdout.trim();
		if (text) break;
	}
	return text;
}

async function scenarioSharing() {
	console.log('\n# 8. Allow other devices to connect (NA-11), in a private network namespace with a LAN and a Tailscale address');
	const hostNetns = process.env.OTOMO_TEST_HOST_NETNS ?? '';
	const netns = readlinkSync('/proc/self/ns/net');
	const links = execFileSync('ip', ['-o', 'link', 'show'], { encoding: 'utf8' }).split('\n').filter(Boolean).map((l) => l.split(':')[1].trim().replace(/@.*/, ''));
	const addresses = execFileSync('ip', ['-o', '-4', 'addr', 'show'], { encoding: 'utf8' });
	const isolated = hostNetns !== '' && netns !== hostNetns && links.sort().join(',') === 'lan0,lo,ts-test0' && addresses.includes(`${LAN}/24`) && addresses.includes(`${TAILSCALE}/32`);
	check('the test runs in its own network namespace with only lo, lan0 and ts-test0', isolated, `${netns} (outside: ${hostNetns}); ${links.join(', ')}`);
	if (!isolated) throw new Error('refusing to let the app listen on other interfaces than the test\'s own');
	if (readlinkSync('/proc/self/ns/user') === process.env.OTOMO_TEST_HOST_USERNS) throw new Error('not in a user namespace');
	check('this user namespace maps the test back to its own uid', process.getuid() === Number(process.env.OTOMO_TEST_UID), `uid ${process.getuid()}`);

	// --- sharing off: the server listens on loopback only
	const app = await App.launch('share-1');
	let server = await app.server();
	await app.ready();
	let page = await app.inspector();
	await overviewConnected(page);
	const token = readToken();
	const loopbackPort = listeningPort(server);
	check('with sharing off the server listens on 127.0.0.1 only', listenAddresses(server).every((a) => a.startsWith('127.0.0.1:')), listenAddresses(server).join(', '));
	let state = await bridgeCall(page, 'getDesktopSettings', {});
	check('getDesktopSettings: available, off, port 5280, the LAN address first and then the Tailscale one',
		state.ok && state.value.available && state.value.sharing === 'off' && !state.value.allowOtherDevices && state.value.port === SHARED_PORT &&
			JSON.stringify(state.value.addresses) === JSON.stringify([{ kind: 'lan', address: LAN, interfaceName: 'lan0' }, { kind: 'tailscale', address: TAILSCALE, interfaceName: 'ts-test0' }]),
		state.ok ? JSON.stringify(state.value.addresses) : `${state.code}: ${state.message}`);
	const closed = await call(`http://${LAN}:${loopbackPort}/health/ready`);
	check('nothing answers on the LAN address', closed.status === 0, closed.error ?? `HTTP ${closed.status}`);
	const early = await bridgeCall(page, 'setDesktopSettings', { keepServerRunning: false, allowOtherDevices: true, port: SHARED_PORT, publicBaseUrl: `http://${LAN}:${SHARED_PORT}` });
	check('turning sharing on before the owner has a password answers password_required', !early.ok && early.code === 'password_required', early.ok ? 'resolved' : early.code);
	const publicHttp = await bridgeCall(page, 'setDesktopSettings', { keepServerRunning: false, allowOtherDevices: true, port: SHARED_PORT, publicBaseUrl: `http://203.0.113.9:${SHARED_PORT}` });
	const otherPort = await bridgeCall(page, 'setDesktopSettings', { keepServerRunning: false, allowOtherDevices: true, port: SHARED_PORT, publicBaseUrl: `http://${LAN}:5281` });
	check('http is refused for a public address and for a private one on another port (invalid_argument, before the password)',
		!publicHttp.ok && publicHttp.code === 'invalid_argument' && !otherPort.ok && otherPort.code === 'invalid_argument',
		`${publicHttp.code}, ${otherPort.code}`);

	// --- the SPA: the owner's password, then "Allow other devices to connect"
	await openDesktopSettings(page);
	await click(page, '[data-testid="desktop-allow-other-devices"]');
	await page.waitFor(`!!document.querySelector('[data-testid="desktop-password"]')`, { what: 'the password form' });
	const saveDisabled = await page.evaluate(`document.querySelector('[data-testid="desktop-save"]').disabled`);
	const chosen = await page.evaluate(`document.querySelector('[data-testid="desktop-address"]:checked')?.value ?? null`);
	check('the SPA asks for a password first, Save waits for it, and the LAN address is chosen', saveDisabled && chosen === LAN, `save disabled: ${saveDisabled}, chosen ${chosen}`);
	const password = randomBytes(18).toString('base64url');
	tokens.add(password);
	await fill(page, '#desktop-password-new', password);
	await fill(page, '#desktop-password-repeat', password);
	await click(page, '[data-testid="desktop-password"] button[type="submit"]');
	await page.waitFor(`!document.querySelector('[data-testid="desktop-password"]') && !document.querySelector('[data-testid="desktop-save"]').disabled`, { what: 'the password to be set' });
	const me = await call(`http://127.0.0.1:${loopbackPort}/api/me`, { token });
	check('the owner has a password now (GET /api/me with the embedded token)', me.status === 200 && me.json.hasPassword === true, `HTTP ${me.status}`);

	await click(page, '[data-testid="desktop-save"]');
	// The server moves to the fixed port: the app loads the SPA again, which comes back to the settings (D48).
	const previous = server;
	await until(() => !alive(previous), 30_000, 'the server to restart for the new settings');
	server = await app.server();
	await until(() => listenAddresses(server).includes(`0.0.0.0:${SHARED_PORT}`), 60_000, `the server on 0.0.0.0:${SHARED_PORT}`);
	await page.waitFor(`location.pathname === '/settings/device' && (${SHARING_STATUS}).includes('http://${LAN}:${SHARED_PORT}')`, { timeoutMs: 90_000, what: 'the settings again, sharing on' });
	check(`saving restarts the server on 0.0.0.0:${SHARED_PORT}, with --public-base-url and the same token`,
		argAfter(server, '--urls') === `http://0.0.0.0:${SHARED_PORT}` && argAfter(server, '--public-base-url') === `http://${LAN}:${SHARED_PORT}` && readToken() === token,
		listenAddresses(server).join(', '));
	check('the reloaded SPA came back to Settings → This device and shows the address', true);
	let conn = await connection(page);
	check('the app itself still connects through 127.0.0.1', conn.baseUrl === `http://127.0.0.1:${SHARED_PORT}` && conn.token === token, conn.baseUrl);
	let saved = readSettings();
	check('desktop.json holds the settings and no token', saved.allowOtherDevices === true && saved.port === SHARED_PORT && saved.publicBaseUrl === `http://${LAN}:${SHARED_PORT}` && ![...tokens].some((t) => readFileSync(SETTINGS_FILE, 'utf8').includes(t)), JSON.stringify(saved));

	// --- the embedded token works from loopback only (D47)
	const local = await call(`http://127.0.0.1:${SHARED_PORT}/api/me`, { token });
	const overLan = await call(`http://${LAN}:${SHARED_PORT}/api/me`, { token });
	const overTailscale = await call(`http://${TAILSCALE}:${SHARED_PORT}/api/me`, { token });
	const forwarded = await call(`http://${LAN}:${SHARED_PORT}/api/me`, { token, headers: { 'X-Forwarded-For': '127.0.0.1' } });
	check('the embedded token works over 127.0.0.1 and is refused over the LAN and Tailscale addresses, X-Forwarded-For or not',
		local.status === 200 && overLan.status === 401 && overTailscale.status === 401 && forwarded.status === 401,
		`loopback ${local.status}, LAN ${overLan.status}, Tailscale ${overTailscale.status}, forwarded ${forwarded.status}`);
	const shutdown = await call(`http://${LAN}:${SHARED_PORT}/api/internal/shutdown`, { method: 'POST', token });
	await sleep(1000);
	check('a shutdown request with the embedded token over the LAN is refused and the server keeps running', shutdown.status === 401 && alive(server) && (await healthy(SHARED_PORT)), `HTTP ${shutdown.status}`);

	// --- pair a "phone" (this process, over the LAN address) with the code the SPA shows
	await click(page, '[data-testid="desktop-pair"]');
	await page.waitFor(`!!document.querySelector('[data-testid="pair-code"]')`, { what: 'the pairing dialog' });
	await sleep(500);
	const shown = await page.evaluate(`({
		code: document.querySelector('[data-testid="pair-code"]').textContent.trim(),
		server: document.querySelector('[data-testid="pair-server"]').textContent.trim(),
		link: document.querySelector('[data-testid="pair-link"]').textContent.trim(),
		modules: Number(document.querySelector('[data-testid="qr-code"]')?.dataset.modules)
	})`);
	tokens.add(shown.code);
	const link = new URL(shown.link);
	const linkUrl = Buffer.from(link.searchParams.get('url') ?? '', 'base64url').toString();
	check('the dialog shows the code, the server address and the otomo://pair link with them',
		shown.server === `http://${LAN}:${SHARED_PORT}` && link.protocol === 'otomo:' && linkUrl === shown.server && link.searchParams.get('code') === shown.code && shown.modules > 20,
		`${shown.server}, ${shown.modules} modules`);
	const scanned = await scanQrCode(app);
	if (scanned === null) console.log('note  zbarimg is not installed: the QR code was not read back');
	else check('the QR code on screen reads back as the link', scanned === shown.link);
	const paired = await call(`http://${LAN}:${SHARED_PORT}/api/devices/pair`, { method: 'POST', body: { code: shown.code, deviceName: 'Test phone', platform: 'Android' } });
	const phone = paired.json?.token;
	if (phone) tokens.add(phone);
	check('the phone pairs over the LAN address and gets a device token', paired.status === 200 && /^otd_[A-Za-z0-9_-]{43}$/.test(phone ?? ''), `HTTP ${paired.status}`);
	const reused = await call(`http://${LAN}:${SHARED_PORT}/api/devices/pair`, { method: 'POST', body: { code: shown.code, deviceName: 'Second phone', platform: 'Android' } });
	check('the code works once', reused.status >= 400 && reused.status < 500, `HTTP ${reused.status}`);
	const phoneMe = await call(`http://${LAN}:${SHARED_PORT}/api/me`, { token: phone });
	check('the device token works over the LAN (REST)', phoneMe.status === 200 && phoneMe.json.authKind === 'device', `HTTP ${phoneMe.status} ${phoneMe.json?.authKind}`);
	const hub = await hubConnects(`http://${LAN}:${SHARED_PORT}`, phone);
	check('the device token works over the LAN (SignalR)', hub === 'ok', hub);
	const viaTailscale = await call(`http://${TAILSCALE}:${SHARED_PORT}/api/me`, { token: phone });
	check('and over the Tailscale address', viaTailscale.status === 200, `HTTP ${viaTailscale.status}`);
	await page.evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })), true`);

	// --- the SPA again: keep running and the Tailscale address; the port stays, so no reload
	await openDesktopSettings(page);
	await click(page, '[data-testid="desktop-keep-running"]');
	await page.evaluate(`[...document.querySelectorAll('[data-testid="desktop-address"]')].find(r => r.value === ${JSON.stringify(TAILSCALE)}).click(), true`);
	await page.evaluate(`window.__na11NoReload = true`);
	const before = server;
	await click(page, '[data-testid="desktop-save"]');
	await page.waitFor(`(document.querySelector('[data-testid="desktop-message"]')?.textContent ?? '').includes('Saved.')`, { timeoutMs: 90_000, what: 'Saved.' });
	server = serverChildren(app.pid)[0] ?? null;
	await until(() => listenAddresses(server).includes(`0.0.0.0:${SHARED_PORT}`), 60_000, 'the restarted server');
	check('keep running and the Tailscale address: the server restarts without --parent-pid and with the new address; the page did not reload',
		server !== before && !cmdline(server).includes('--parent-pid') && argAfter(server, '--public-base-url') === `http://${TAILSCALE}:${SHARED_PORT}` && (await page.evaluate('window.__na11NoReload === true')),
		`${argAfter(server, '--urls')} ${argAfter(server, '--public-base-url')}`);
	saved = readSettings();
	check('desktop.json: keep running, sharing, the Tailscale address', saved.keepServerRunning === true && saved.allowOtherDevices === true && saved.publicBaseUrl === `http://${TAILSCALE}:${SHARED_PORT}`, JSON.stringify(saved));
	const info = existsSync(INFO_FILE) ? JSON.parse(readFileSync(INFO_FILE, 'utf8')) : null;
	check('embedded.json records the kept server as serving other devices at that address', info?.pid === server && info.allowOtherDevices === true && info.publicBaseUrl === `http://${TAILSCALE}:${SHARED_PORT}`, JSON.stringify(info));
	check('the paired phone still works after the restart', (await call(`http://${LAN}:${SHARED_PORT}/api/me`, { token: phone })).status === 200);

	// --- closed app: the kept server still serves the phone; the next launch reconnects to it
	app.closeWindow();
	await app.exited(35_000);
	await sleep(2000);
	check('with the app closed the kept server still listens on 0.0.0.0 and serves the phone',
		alive(server) && listenAddresses(server).includes(`0.0.0.0:${SHARED_PORT}`) && (await call(`http://${LAN}:${SHARED_PORT}/api/me`, { token: phone })).status === 200);
	const second = await App.launch('share-2');
	await second.ready();
	page = await second.inspector();
	await overviewConnected(page);
	state = await bridgeCall(page, 'getDesktopSettings', {});
	check('the next launch reconnects to the kept, shared server', /Reconnected to the embedded server kept running/.test(second.log()) && serverChildren(second.pid).length === 0 && state.ok && state.value.sharing === 'on', state.ok ? state.value.sharing : state.code);

	// --- the SPA: both off again; the port stays free on loopback, so the page does not reload
	await openDesktopSettings(page);
	await click(page, '[data-testid="desktop-allow-other-devices"]');
	await click(page, '[data-testid="desktop-keep-running"]');
	await click(page, '[data-testid="desktop-save"]');
	await until(() => !alive(server), 30_000, 'the kept server to stop');
	server = await second.server();
	await page.waitFor(`location.pathname === '/settings/device' && !!document.querySelector('[data-testid="desktop-allow-other-devices"]') && !document.querySelector('[data-testid="desktop-allow-other-devices"]').checked && !(${SHARING_STATUS}).includes('connect at')`, { timeoutMs: 90_000, what: 'the settings with sharing off' });
	await until(() => listenAddresses(server).length > 0, 30_000, 'the restarted server to listen');
	const lanAfter = await call(`http://${LAN}:${SHARED_PORT}/api/me`, { token: phone });
	check('turning both off restarts the server on 127.0.0.1 only (watching the app again); the phone cannot connect',
		listenAddresses(server).every((a) => a.startsWith('127.0.0.1:')) && cmdline(server).includes('--parent-pid') && lanAfter.status === 0,
		`${listenAddresses(server).join(', ')}; LAN: ${lanAfter.error ?? lanAfter.status}`);
	saved = readSettings();
	check('desktop.json: both off, the port and address kept for next time', saved.keepServerRunning === false && saved.allowOtherDevices === false && saved.port === SHARED_PORT, JSON.stringify(saved));
	second.closeWindow();
	await second.exited(35_000);
	await until(() => !alive(server), 30_000, 'the server to stop with the app');

	// --- the fixed port is taken: sharing waits, and saving again once it is free starts it
	const blocker = createServer();
	await new Promise((resolve, reject) => blocker.once('error', reject).listen(SHARED_PORT, '0.0.0.0', resolve));
	writeFileSync(SETTINGS_FILE, JSON.stringify({ ...saved, allowOtherDevices: true, publicBaseUrl: `http://${LAN}:${SHARED_PORT}` }));
	const third = await App.launch('share-3');
	server = await third.server();
	await third.ready();
	page = await third.inspector();
	await overviewConnected(page);
	state = await bridgeCall(page, 'getDesktopSettings', {});
	check('with the port taken the server runs on a loopback port and sharing says portInUse',
		state.ok && state.value.sharing === 'portInUse' && listenAddresses(server).every((a) => a.startsWith('127.0.0.1:')) && /Port 5280 is in use/.test(third.log()),
		state.ok ? `${state.value.sharing}; ${listenAddresses(server).join(', ')}` : state.code);
	await openDesktopSettings(page);
	const shownInUse = await page.evaluate(SHARING_STATUS);
	check('the SPA says the port is used by another program', /Port 5280 is used by another program/.test(shownInUse), shownInUse);
	await new Promise((resolve) => blocker.close(resolve));
	// Saving the same settings again retries the port (a reload follows: the server moves to it).
	await page.evaluate(`(window.__OTOMO_NATIVE__.invoke('setDesktopSettings', ${JSON.stringify({ keepServerRunning: false, allowOtherDevices: true, port: SHARED_PORT, publicBaseUrl: `http://${LAN}:${SHARED_PORT}` })}).catch(() => {}), true)`);
	const waiting = server;
	await until(() => !alive(waiting), 30_000, 'the server to restart');
	server = await third.server();
	await until(() => listenAddresses(server).includes(`0.0.0.0:${SHARED_PORT}`), 60_000, 'the server on the freed port');
	check('once the port is free, saving again moves the server to it', true, listenAddresses(server).join(', '));
	third.closeWindow();
	await third.exited(35_000);
	await until(() => !alive(server), 30_000, 'the server to stop with the app');
	check('the server stopped with the app; embedded.json and the token file are gone', !existsSync(INFO_FILE) && !existsSync(TOKEN_FILE));
}

// --- AU-06: the update from version A to version B ------------------------------------------------------------------

/** The app processes launched from the AppImage file <file> (by its runtime, which sets APPIMAGE), except <except>. */
function launchesOf(file, except) {
	return readdirSync('/proc').filter((e) => /^\d+$/.test(e)).map(Number).filter((pid) => {
		if (pid === except || !alive(pid) || !exePath(pid)?.endsWith(APP_EXECUTABLE)) return false;
		try {
			return environ(pid).APPIMAGE === file;
		} catch {
			return false;
		}
	});
}

async function updateState(page) {
	const result = await bridgeCall(page, 'getAppUpdate');
	return result.ok ? result.value : { support: `error ${result.code}` };
}

function sha256(file) {
	return createHash('sha256').update(readFileSync(file)).digest('hex');
}

const UPDATE_STATUS = `document.querySelector('[data-testid="app-update-status"]')?.textContent?.trim() ?? ''`;

async function scenarioUpdate() {
	console.log(`\n# 11. App update (spec 24 AU-06): ${UPDATE_FROM} → ${UPDATE_TO} from a local feed, one button and a restart`);
	// Velopack keeps the downloaded package in /var/tmp/velopack/<id>; the folder is removed afterwards if this test
	// made it.
	const velopackKept = existsSync(VELOPACK_DIR);
	const file = realpathSync(APPIMAGE);
	const app = await App.launch('update', APP, [], { OTOMO_UPDATE_URL: UPDATE_FEED });
	const server = await app.server();
	await app.ready();
	const token = readToken();
	const port = listeningPort(server);
	const page = await app.inspector();
	await overviewConnected(page);

	const before = await updateState(page);
	check(`version A reports updates as supported, from its AppImage (${UPDATE_FROM})`,
		before.support === 'supported' && before.currentVersion === UPDATE_FROM, `${before.support} ${before.currentVersion}`);
	const agentName = `Made before the update ${randomBytes(4).toString('hex')}`;
	const created = await call(`http://127.0.0.1:${port}/api/agents`, { method: 'POST', token, body: { name: agentName } });
	check('version A keeps an agent in its data', created.status === 201 || created.status === 200, `HTTP ${created.status}`);

	// The user's side: Settings → This device → Check for updates; the download ends in "Restart to update".
	await openDesktopSettings(page);
	await click(page, '[data-testid="app-update-check"]');
	await page.waitFor(`!!document.querySelector('[data-testid="app-update-restart"]')`, { timeoutMs: 180_000, what: 'Restart to update' });
	const ready = await updateState(page);
	check(`the check finds and downloads ${UPDATE_TO}, and the card offers "Restart to update"`,
		ready.status === 'ready' && ready.availableVersion === UPDATE_TO, `${ready.status} ${ready.availableVersion}: "${await page.evaluate(UPDATE_STATUS)}"`);
	await page.waitFor(`!!document.querySelector('[data-testid="app-update-banner"]')`, { timeoutMs: 10_000, what: 'the update banner' })
		.then(() => check('the banner offers the restart too', true))
		.catch(() => check('the banner offers the restart too', false));
	app.screenshot('ready');

	const clickedAt = Date.now();
	await click(page, '[data-testid="app-update-restart"]');
	await until(() => !alive(server), 60_000, 'version A to stop its server');
	const exit = await app.exited(60_000);
	check('"Restart to update" stops the server and ends version A', true, `app exit ${exit.code ?? exit.signal}`);

	const next = await until(() => launchesOf(file, app.pid)[0], 120_000, 'the restarted app from the AppImage');
	started.add(next);
	const restartedIn = (Date.now() - clickedAt) / 1000;
	check('the updater replaced the AppImage file with version B', sha256(file) === sha256(UPDATE_IMAGE), file);
	check('it started the app again from the same AppImage file', environ(next).APPIMAGE === file, `pid ${next} after ${restartedIn.toFixed(1)} s`);
	const nextServer = await until(() => serverChildren(next)[0], 90_000, 'version B: otomo-server child');
	started.add(nextServer);
	// The restarted app inherits A's environment, so its inspector listens on the same port.
	const restarted = new App('update-b', { pid: next, on() {} }, app.inspectorPort, app.logFile);
	const nextPage = await until(() => Inspector.connect(app.inspectorPort).catch(() => null), 90_000, 'version B: the inspector');
	restarted.inspected = nextPage;
	await overviewConnected(nextPage, 90_000);
	const after = await updateState(nextPage);
	check(`version B runs (${UPDATE_TO}) and has nothing more to install`,
		after.currentVersion === UPDATE_TO && after.status !== 'ready' && after.support === 'supported', `${after.currentVersion} ${after.status}`);
	const nextToken = readToken();
	const nextPort = listeningPort(nextServer);
	const agents = await call(`http://127.0.0.1:${nextPort}/api/agents`, { token: nextToken });
	check("version B's embedded server is running with version A's data (the agent is there)",
		agents.status === 200 && (agents.json?.items ?? []).some((a) => a.name === agentName), `HTTP ${agents.status}`);
	restarted.screenshot('updated');

	restarted.closeWindow();
	await until(() => !alive(nextServer), 30_000, 'version B: the server to stop after the window closed');
	await until(() => !alive(next), 35_000, 'version B: app exit');
	nextPage.close();
	await until(() => appimageMounts().length === 0, 10_000, 'the AppImage mounts to go').catch(() => null);
	if (!velopackKept) rmSync(VELOPACK_DIR, { recursive: true, force: true });
}

function filesUnder(folder) {
	if (!existsSync(folder)) return [];
	return readdirSync(folder, { recursive: true, withFileTypes: true })
		.filter((e) => e.isFile())
		.map((e) => join(e.parentPath, e.name));
}

function scanForTokens() {
	console.log('\n# 7. The tokens are in no log and no file other than embedded.token and the Secret Service');
	const files = [...appLogs, join(ARTIFACTS, 'sway.log')];
	const logs = join(DATA, 'logs');
	if (existsSync(logs)) files.push(...readdirSync(logs).map((f) => join(logs, f)));
	const hits = files.filter((f) => {
		const text = readFileSync(f, 'utf8');
		return [...tokens].some((t) => text.includes(t));
	});
	check(`no token (${tokens.size} seen) in the app's logs or the server's log files (${files.length} files)`, tokens.size > 0 && hits.length === 0, hits.join(', '));
	// Everything the test's processes wrote: the app's data folder, both servers' data, the keyring folder (encrypted),
	// XDG folders and artifacts. embedded.token holds the embedded server's token by design (0600).
	// Not the copy of the publish folder (scenario 5) or the private bus's sockets.
	// With --appimage, not the AppImage's mounts (read-only, the app's files) or the files taken from it.
	const skip = [join(WORK, 'without-server'), join(WORK, 'runtime'), join(WORK, 'appimage')].map((d) => d + '/');
	const all = filesUnder(WORK).filter((f) => f !== TOKEN_FILE && !skip.some((d) => f.startsWith(d)));
	const fileHits = all.filter((f) => {
		const bytes = readFileSync(f);
		return [...tokens].some((t) => bytes.includes(t));
	});
	check(`no token in any other file under the work folder (${all.length} files)`, fileHits.length === 0, fileHits.join(', '));
}

/** Every scenario but NA-11's, in the test's own network namespace. */
async function mainPhase(token) {
	// OTOMO_TEST_ONLY=start,sigterm,crashes,keep,missing,pairing,integrations,links,resume,home,update,sharing runs some of
	// the scenarios; sharing runs as a second phase of the shell script (OTOMO_TEST_PHASE=sharing), and update only with
	// an AppImage and the feed of a newer version (scripts/test-app-update.sh, spec 24 AU-06).
	const only = process.env.OTOMO_TEST_ONLY?.split(',');
	const run = (name) => !only || only.includes(name);
	let notifications = null;
	let keyboard = null;
	try {
		if (PUBLISHED) checkPublishFolder();
		// NA-08: notifications from every scenario (the contract page's too) go to the stand-in; a keyboard for wtype.
		notifications = await NotificationServer.start();
		keyboard = startKeyboard();
		if (run('start')) token = await scenarioStartKillQuit();
		if (run('sigterm')) await scenarioSigterm(token);
		if (run('crashes')) await scenarioCrashBudget();
		if (run('keep')) await scenarioKeepRunning();
		if (PUBLISHED && !APPIMAGE && run('missing')) await scenarioMissingServer();
		if (run('pairing')) await scenarioPairing();
		if (run('integrations')) await scenarioIntegrations(notifications);
		if (run('links')) await scenarioLaunchLinks();
		if (run('resume')) await scenarioResume();
		if (run('home')) await scenarioHomeScriptBlocks();
		if (APPIMAGE && UPDATE_FEED && run('update')) await scenarioUpdate();
		await notifications.stop();
		keyboard.kill('SIGTERM');
		if (APPIMAGE) check('no AppImage mount of the app is left', appimageMounts().length === 0, appimageMounts().join(', '));
		scanForTokens();
	} catch (e) {
		keyboard?.kill('SIGTERM');
		throw e;
	}
	return token;
}

async function main() {
	try {
		if (process.env.OTOMO_TEST_PHASE === 'sharing') {
			// NA-11, its own phase in a private network namespace (see test-native-linux.sh).
			await scenarioSharing();
			scanForTokens();
		} else {
			await mainPhase(null);
		}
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

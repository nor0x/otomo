// otomo-browser: the Playwright side of the sandbox browser (spec 10 §5.1). One persistent Chromium context with the
// profile on the sandbox volume, tabs with short IDs, accessibility snapshots with element refs (`[ref=eN]`), actions
// on refs, screenshots, evaluate, downloads and uploads. Everything a page returns is untrusted data for the caller.

import { createRequire } from 'node:module';
import fs from 'node:fs/promises';
import path from 'node:path';

const require = createRequire(import.meta.url);

export const VIEWPORT = { width: 1280, height: 800 };
export const DEFAULT_SNAPSHOT_CHARS = 15_000;
export const MAX_SNAPSHOT_CHARS = 100_000;
export const MAX_EVALUATE_BYTES = 100 * 1024;
export const MAX_DOWNLOAD_BYTES = 200 * 1024 * 1024;
const ACTION_TIMEOUT_MS = 10_000;
const NAVIGATION_TIMEOUT_MS = 30_000;
const WAIT_UNTIL = new Set(['load', 'domcontentloaded', 'networkidle', 'commit']);
const ACTIONS = new Set([
	'click',
	'type',
	'fill',
	'press',
	'select',
	'hover',
	'scroll',
	'check',
	'upload'
]);

/** An error answered as `{ errorCode, message }` with an HTTP status. */
export class BrowserError extends Error {
	constructor(status, errorCode, message) {
		super(message);
		this.status = status;
		this.errorCode = errorCode;
	}
}

const bad = (code, message) => new BrowserError(400, code, message);

/**
 * Chromium flags. The DevTools protocol runs over a pipe (Playwright's default): no remote debugging port is opened, so
 * nothing in or outside the container can attach to the browser (spec 10 §8). Flags from callers are never accepted.
 */
export function chromiumArgs(mode) {
	const args = [
		'--password-store=basic',
		'--no-first-run',
		'--no-default-browser-check',
		'--disable-features=Translate'
	];
	if (mode === 'headful') {
		args.push(
			'--window-position=0,0',
			`--window-size=${VIEWPORT.width},${VIEWPORT.height}`,
			'--start-maximized'
		);
	}
	return args;
}

/** Only web pages, local files and the blank page: `javascript:` and `data:` URLs would run scripts without approval. */
export function checkUrl(value) {
	let url;
	try {
		url = new URL(value);
	} catch {
		throw bad('invalid_url', 'The URL is not valid. Use an absolute http(s) URL.');
	}
	if (
		url.protocol === 'http:' ||
		url.protocol === 'https:' ||
		url.protocol === 'file:' ||
		url.href === 'about:blank'
	) {
		return url.href;
	}
	throw bad('invalid_url', `URLs with the scheme '${url.protocol}' cannot be opened. Use http(s).`);
}

/** A file name for the downloads folder: no folders, no control characters, at most 200 characters. */
export function safeFileName(name) {
	// eslint-disable-next-line no-control-regex
	let clean = String(name ?? '')
		.replace(/[\u0000-\u001f\u007f/\\]/g, '_')
		.trim();
	clean = clean.replace(/^\.+/, '');
	if (clean.length > 200) {
		const ext = path.extname(clean).slice(0, 20);
		clean = clean.slice(0, 200 - ext.length) + ext;
	}
	return clean || 'download';
}

/** Cuts text at `max` characters with a note. */
export function truncate(text, max) {
	if (text.length <= max) {
		return { text, truncated: false };
	}
	return {
		text: `${text.slice(0, max)}\n[truncated: ${text.length - max} more characters]`,
		truncated: true
	};
}

export class BrowserService {
	/**
	 * @param {{ profileDir: string, home: string, workspace: string, downloadsDir: string, executablePath?: string, display?: string, log?: (msg: string) => void }} options
	 */
	constructor(options) {
		this.options = options;
		this.context = null;
		this.mode = null;
		this.tabIds = new WeakMap();
		this.nextTab = 1;
		this.active = null;
		this.queue = Promise.resolve();
		this.notes = [];
		this.log = options.log ?? (() => {});
	}

	/** Runs operations one at a time, so two requests never interleave on the same page. */
	serial(work) {
		const run = this.queue.then(work, work);
		this.queue = run.catch(() => {});
		return run;
	}

	// ---- lifecycle --------------------------------------------------------------------------------------------------

	async start(mode) {
		if (mode !== 'headless' && mode !== 'headful') {
			throw bad('invalid_mode', "mode must be 'headless' or 'headful'.");
		}
		if (this.context && this.mode === mode) {
			return { status: 'running' };
		}
		if (this.context) {
			await this.stop();
		}
		const { chromium } = require('playwright');
		await fs.mkdir(this.options.profileDir, { recursive: true, mode: 0o700 });
		const env = { ...process.env };
		if (mode === 'headful') {
			if (!this.options.display) {
				throw new BrowserError(
					409,
					'display_unavailable',
					'The headful browser needs a display; DISPLAY is not set.'
				);
			}
			env.DISPLAY = this.options.display;
		}
		try {
			this.context = await chromium.launchPersistentContext(this.options.profileDir, {
				headless: mode === 'headless',
				executablePath: this.options.executablePath || undefined,
				viewport: mode === 'headless' ? VIEWPORT : null,
				args: chromiumArgs(mode),
				env,
				acceptDownloads: true
			});
		} catch (error) {
			this.context = null;
			throw new BrowserError(
				500,
				'browser_start_failed',
				`Chromium did not start: ${firstLine(error)}`
			);
		}
		this.mode = mode;
		this.context.setDefaultTimeout(ACTION_TIMEOUT_MS);
		this.context.setDefaultNavigationTimeout(NAVIGATION_TIMEOUT_MS);
		this.context.on('page', (page) => this.adopt(page, true));
		this.context.on('close', () => {
			if (this.context && this.context.pages().length === 0) {
				this.log('browser context closed');
			}
		});
		for (const page of this.context.pages()) {
			this.adopt(page, false);
		}
		if (this.context.pages().length === 0) {
			await this.context.newPage();
		}
		this.active = this.context.pages()[0];
		this.log(`browser started (${mode})`);
		return { status: 'started' };
	}

	async stop() {
		const context = this.context;
		this.context = null;
		this.mode = null;
		this.active = null;
		if (context) {
			await context.close().catch(() => {});
			this.log('browser stopped');
		}
	}

	adopt(page, fromEvent) {
		if (this.tabIds.has(page)) {
			return;
		}
		const id = `t${this.nextTab++}`;
		this.tabIds.set(page, id);
		page.on('close', () => {
			if (this.active === page) {
				this.active = this.pages().at(-1) ?? null;
			}
		});
		if (fromEvent && this.active) {
			// A popup or target=_blank link: the model works in the new tab next and is told so.
			this.active = page;
			this.notes.push(`A new tab ${id} opened and is now the active tab.`);
		}
	}

	pages() {
		return this.context ? this.context.pages().filter((p) => !p.isClosed()) : [];
	}

	requireContext() {
		if (!this.context) {
			throw new BrowserError(
				409,
				'browser_not_running',
				'The browser is not running. Start it first.'
			);
		}
	}

	page(tabId) {
		this.requireContext();
		if (tabId) {
			const page = this.pages().find((p) => this.tabIds.get(p) === tabId);
			if (!page) {
				throw new BrowserError(404, 'tab_not_found', `There is no tab '${tabId}'.`);
			}
			return page;
		}
		if (!this.active || this.active.isClosed()) {
			this.active = this.pages().at(-1) ?? null;
		}
		if (!this.active) {
			throw new BrowserError(
				409,
				'no_tab',
				'The browser has no open tab. Open one with tabs op=new.'
			);
		}
		return this.active;
	}

	takeNotes() {
		const notes = this.notes.join(' ');
		this.notes = [];
		return notes || undefined;
	}

	// ---- state and tabs ---------------------------------------------------------------------------------------------

	async state() {
		if (!this.context) {
			return { running: false, mode: null, tabs: [] };
		}
		return { running: true, mode: this.mode, tabs: await this.tabList() };
	}

	async tabList() {
		const list = [];
		for (const page of this.pages()) {
			list.push({
				id: this.tabIds.get(page),
				url: page.url(),
				title: await page.title().catch(() => ''),
				active: page === this.active
			});
		}
		return list;
	}

	async tabs({ op, tabId, url }) {
		this.requireContext();
		switch (op) {
			case 'new': {
				const target = url ? checkUrl(url) : null;
				const page = await this.context.newPage();
				this.adopt(page, false);
				this.active = page;
				this.notes = [];
				if (target) {
					await this.goto(page, target, 'load');
				}
				break;
			}
			case 'close': {
				const page = this.page(tabId);
				await page.close();
				break;
			}
			case 'activate': {
				if (!tabId) {
					throw bad('invalid_request', 'tabId is required to activate a tab.');
				}
				const page = this.page(tabId);
				this.active = page;
				await page.bringToFront().catch(() => {});
				break;
			}
			case 'list':
				break;
			default:
				throw bad('invalid_request', "op must be 'new', 'close', 'activate' or 'list'.");
		}
		return { tabs: await this.tabList() };
	}

	// ---- navigation and snapshots -----------------------------------------------------------------------------------

	async goto(page, url, waitUntil) {
		try {
			const response = await page.goto(url, { waitUntil });
			return response?.status() ?? null;
		} catch (error) {
			const message = firstLine(error);
			if (message.includes('Download is starting')) {
				throw new BrowserError(
					409,
					'navigation_is_download',
					'This URL starts a download. Use the download tool for it.'
				);
			}
			if (message.includes('Timeout')) {
				throw new BrowserError(
					504,
					'navigation_timeout',
					`The page did not finish loading within ${NAVIGATION_TIMEOUT_MS / 1000} s.`
				);
			}
			throw new BrowserError(502, 'navigation_failed', message);
		}
	}

	async navigate({ url, tabId, waitUntil }) {
		const target = checkUrl(url);
		if (waitUntil && !WAIT_UNTIL.has(waitUntil)) {
			throw bad(
				'invalid_request',
				'waitUntil must be load, domcontentloaded, networkidle or commit.'
			);
		}
		const page = this.page(tabId);
		this.active = page;
		const status = await this.goto(page, target, waitUntil ?? 'load');
		return { url: page.url(), title: await page.title().catch(() => ''), status };
	}

	async snapshot({ tabId, maxChars } = {}) {
		const page = this.page(tabId);
		const limit = Math.min(
			Math.max(Number(maxChars) || DEFAULT_SNAPSHOT_CHARS, 1000),
			MAX_SNAPSHOT_CHARS
		);
		let tree;
		try {
			tree = await page.ariaSnapshot({ mode: 'ai', timeout: ACTION_TIMEOUT_MS });
		} catch (error) {
			throw new BrowserError(502, 'snapshot_failed', firstLine(error));
		}
		const { text, truncated } = truncate(tree, limit);
		return {
			url: page.url(),
			title: await page.title().catch(() => ''),
			tabId: this.tabIds.get(page),
			snapshot: text,
			truncated
		};
	}

	// ---- actions ----------------------------------------------------------------------------------------------------

	/** The element of a ref from the latest snapshot; fails at once (not after the action timeout) when it is gone. */
	async locator(page, ref) {
		if (typeof ref !== 'string' || !/^[a-z0-9]{1,16}$/i.test(ref)) {
			throw bad('invalid_ref', 'ref must be an element ref from the latest snapshot, such as e12.');
		}
		const locator = page.getByRef(ref);
		if ((await locator.count().catch(() => 0)) === 0) {
			throw new BrowserError(
				404,
				'ref_not_found',
				`There is no element '${ref}' on the page. Take a new snapshot and use a current ref.`
			);
		}
		return locator;
	}

	async act(request) {
		const { action, ref, text, key, value, tabId, direction, amount, paths } = request;
		if (!ACTIONS.has(action)) {
			throw bad('invalid_request', `action must be one of ${[...ACTIONS].join(', ')}.`);
		}
		const page = this.page(tabId);
		this.active = page;
		this.notes = [];
		try {
			switch (action) {
				case 'click': {
					// A click that opens a tab (target=_blank, window.open): wait briefly for it, so the result names it.
					const popup = this.context.waitForEvent('page', { timeout: 1000 }).catch(() => null);
					await (await this.locator(page, ref)).click();
					await Promise.race([popup, page.waitForTimeout(300)]);
					break;
				}
				case 'type':
					await (await this.locator(page, ref)).pressSequentially(String(text ?? ''));
					break;
				case 'fill':
					await (await this.locator(page, ref)).fill(String(text ?? ''));
					break;
				case 'press':
					if (!key) {
						throw bad('invalid_request', 'key is required, for example Enter or Control+A.');
					}
					if (ref) {
						await (await this.locator(page, ref)).press(key);
					} else {
						await page.keyboard.press(key);
					}
					break;
				case 'select':
					await (await this.locator(page, ref)).selectOption(String(value ?? ''));
					break;
				case 'hover':
					await (await this.locator(page, ref)).hover();
					break;
				case 'check':
					if (value === false || value === 'false') {
						await (await this.locator(page, ref)).uncheck();
					} else {
						await (await this.locator(page, ref)).check();
					}
					break;
				case 'scroll':
					await this.scroll(page, ref, direction, amount);
					break;
				case 'upload':
					await this.upload(page, ref, paths);
					break;
			}
		} catch (error) {
			if (error instanceof BrowserError && error.errorCode !== 'ref_not_found') {
				throw error;
			}
			return {
				ok: false,
				note: error instanceof BrowserError ? error.message : actionFailure(error),
				url: page.url()
			};
		}
		// Let a click's navigation or rendering settle before the caller takes a snapshot.
		await page.waitForLoadState('domcontentloaded', { timeout: 5000 }).catch(() => {});
		const current = this.active && !this.active.isClosed() ? this.active : page;
		return {
			ok: true,
			note: this.takeNotes(),
			url: current.url(),
			tabId: this.tabIds.get(current)
		};
	}

	async scroll(page, ref, direction, amount) {
		if (ref) {
			await (await this.locator(page, ref)).scrollIntoViewIfNeeded();
			return;
		}
		const pixels = Math.min(Math.max(Number(amount) || 600, 1), 20_000);
		const [dx, dy] =
			direction === 'up'
				? [0, -pixels]
				: direction === 'left'
					? [-pixels, 0]
					: direction === 'right'
						? [pixels, 0]
						: direction === undefined || direction === 'down'
							? [0, pixels]
							: (() => {
									throw bad('invalid_request', 'direction must be up, down, left or right.');
								})();
		await page.mouse.wheel(dx, dy);
		await page.waitForTimeout(150);
	}

	/** Paths must be files under the sandbox user's home folder. */
	async resolveUploads(paths) {
		if (!Array.isArray(paths) || paths.length === 0 || paths.length > 20) {
			throw bad('invalid_request', 'paths must list 1 to 20 files.');
		}
		const home = await fs.realpath(this.options.home);
		const files = [];
		for (const p of paths) {
			if (typeof p !== 'string' || p.length === 0) {
				throw bad('invalid_path', 'Every path must be a non-empty string.');
			}
			const absolute = path.resolve(
				this.options.workspace,
				p.startsWith('~/') ? path.join(this.options.home, p.slice(2)) : p
			);
			let real;
			try {
				real = await fs.realpath(absolute);
			} catch {
				throw new BrowserError(404, 'file_not_found', `The file '${p}' does not exist.`);
			}
			if (real !== home && !real.startsWith(home + path.sep)) {
				throw bad('path_outside_home', `Only files under ${this.options.home} can be uploaded.`);
			}
			const stat = await fs.stat(real);
			if (!stat.isFile()) {
				throw bad('not_a_file', `'${p}' is not a file.`);
			}
			files.push(real);
		}
		return files;
	}

	async upload(page, ref, paths) {
		const files = await this.resolveUploads(paths);
		const target = await this.locator(page, ref);
		try {
			await target.setInputFiles(files, { timeout: 3000 });
		} catch {
			// Not a file input (e.g. a button that opens the file dialog): click it and answer the dialog.
			const chooser = page.waitForEvent('filechooser', { timeout: ACTION_TIMEOUT_MS });
			await target.click();
			await (await chooser).setFiles(files);
		}
	}

	// ---- screenshots, evaluate, downloads ---------------------------------------------------------------------------

	async screenshot({ tabId, fullPage, ref } = {}) {
		const page = this.page(tabId);
		try {
			if (ref) {
				return await (await this.locator(page, ref)).screenshot({ type: 'png' });
			}
			return await page.screenshot({ type: 'png', fullPage: fullPage === true });
		} catch (error) {
			if (error instanceof BrowserError) {
				throw error;
			}
			throw new BrowserError(502, 'screenshot_failed', firstLine(error));
		}
	}

	async evaluate({ expression, tabId }) {
		if (typeof expression !== 'string' || expression.trim() === '') {
			throw bad('invalid_request', 'expression is required.');
		}
		const page = this.page(tabId);
		let value;
		try {
			value = await page.evaluate(expression);
		} catch (error) {
			return { ok: false, error: firstLine(error) };
		}
		let json;
		try {
			json = JSON.stringify(value === undefined ? null : value);
		} catch {
			json = JSON.stringify(String(value));
		}
		const bytes = Buffer.byteLength(json, 'utf8');
		if (bytes <= MAX_EVALUATE_BYTES) {
			return { ok: true, result: json, truncated: false };
		}
		const cut = Buffer.from(json, 'utf8')
			.subarray(0, MAX_EVALUATE_BYTES)
			.toString('utf8')
			.replace(/�$/, '');
		return { ok: true, result: cut, truncated: true, totalBytes: bytes };
	}

	async downloadsDir() {
		await fs.mkdir(this.options.downloadsDir, { recursive: true });
		const real = await fs.realpath(this.options.downloadsDir);
		const workspace = await fs.realpath(this.options.workspace);
		if (!real.startsWith(workspace + path.sep)) {
			throw bad('invalid_downloads_folder', 'The downloads folder is outside the workspace.');
		}
		return real;
	}

	/** A free path for `name` in the downloads folder; never outside it, never an existing file or link. */
	async target(name) {
		const dir = await this.downloadsDir();
		const clean = safeFileName(name);
		const ext = path.extname(clean);
		const stem = clean.slice(0, clean.length - ext.length);
		for (let n = 0; n < 1000; n++) {
			const candidate = path.join(dir, n === 0 ? clean : `${stem} (${n})${ext}`);
			if (path.dirname(candidate) !== dir) {
				throw bad('invalid_file_name', 'The file name is not usable.');
			}
			try {
				await fs.lstat(candidate);
			} catch {
				return candidate;
			}
		}
		throw new BrowserError(
			409,
			'too_many_files',
			'The downloads folder has too many files with this name.'
		);
	}

	async download({ ref, url, tabId }) {
		const page = this.page(tabId);
		if (!ref && !url) {
			throw bad('invalid_request', 'Give either ref (a link or button that downloads) or url.');
		}
		let file;
		let size;
		if (ref) {
			let download;
			try {
				const pending = page.waitForEvent('download', { timeout: 30_000 });
				await (await this.locator(page, ref)).click();
				download = await pending;
			} catch (error) {
				if (error instanceof BrowserError) {
					throw error;
				}
				throw new BrowserError(502, 'download_failed', `No download started: ${firstLine(error)}`);
			}
			file = await this.target(download.suggestedFilename());
			await download.saveAs(file);
			size = (await fs.stat(file)).size;
		} else {
			const target = checkUrl(url);
			let response;
			try {
				// The browser's own cookies apply, so files behind a login can be fetched.
				response = await this.context.request.get(target, { timeout: 60_000, maxRedirects: 10 });
			} catch (error) {
				throw new BrowserError(502, 'download_failed', firstLine(error));
			}
			if (!response.ok()) {
				throw new BrowserError(502, 'download_failed', `The server answered ${response.status()}.`);
			}
			const length = Number(response.headers()['content-length'] ?? 0);
			if (length > MAX_DOWNLOAD_BYTES) {
				throw new BrowserError(
					413,
					'download_too_large',
					`Files above ${MAX_DOWNLOAD_BYTES / 1024 / 1024} MB cannot be downloaded here.`
				);
			}
			const body = await response.body();
			if (body.length > MAX_DOWNLOAD_BYTES) {
				throw new BrowserError(
					413,
					'download_too_large',
					`Files above ${MAX_DOWNLOAD_BYTES / 1024 / 1024} MB cannot be downloaded here.`
				);
			}
			file = await this.target(fileNameFrom(response.headers()['content-disposition'], target));
			await fs.writeFile(file, body, { flag: 'wx' });
			size = body.length;
		}
		return { path: file, size };
	}
}

/** The file name from Content-Disposition, else the last part of the URL path. */
export function fileNameFrom(disposition, url) {
	if (disposition) {
		const star = /filename\*\s*=\s*(?:UTF-8''|utf-8'')([^;]+)/i.exec(disposition);
		if (star) {
			try {
				return decodeURIComponent(star[1].trim().replace(/^"|"$/g, ''));
			} catch {
				// fall through
			}
		}
		const plain = /filename\s*=\s*"?([^";]+)"?/i.exec(disposition);
		if (plain) {
			return plain[1].trim();
		}
	}
	try {
		const last = new URL(url).pathname.split('/').filter(Boolean).at(-1);
		return last ? decodeURIComponent(last) : 'download';
	} catch {
		return 'download';
	}
}

function firstLine(error) {
	const message = error instanceof Error ? error.message : String(error);
	// Playwright adds call logs after the first line; they can be long and repeat page content.
	return message.split('\n')[0].slice(0, 500);
}

function actionFailure(error) {
	const message = firstLine(error);
	if (/Timeout|timeout/.test(message)) {
		return `The action did not complete within ${ACTION_TIMEOUT_MS / 1000} s: the element may be hidden, disabled or gone. Take a new snapshot and use a current ref. (${message})`;
	}
	return message;
}

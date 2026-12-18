// BR-01: otomo-browser against the local fixture pages (tests/fixtures/web/), headless.
//   NODE_PATH=<a node_modules with playwright> node --test --test-concurrency=1 sandbox/browser/test/

import { after, before, describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import fsp from 'node:fs/promises';
import path from 'node:path';
import { chromiumArgs, checkUrl, fileNameFrom, safeFileName } from '../browser.mjs';
import { matchGolden, refOf, startFixtureServer, startService } from './helpers.mjs';

const PNG = Buffer.from([0x89, 0x50, 0x4e, 0x47]);

let web;
let svc;

before(async () => {
	web = await startFixtureServer();
	svc = await startService();
	const started = await svc.call('POST', '/v1/browser/start', { mode: 'headless' });
	assert.equal(started.status, 200, JSON.stringify(started.body));
});

after(async () => {
	await svc?.dispose();
	await web?.close();
});

async function open(page) {
	const res = await svc.call('POST', '/v1/browser/navigate', { url: `${web.base}/${page}` });
	assert.equal(res.status, 200, JSON.stringify(res.body));
	return res.body;
}

async function snapshot(body = {}) {
	const res = await svc.call('POST', '/v1/browser/snapshot', body);
	assert.equal(res.status, 200, JSON.stringify(res.body));
	return res.body;
}

async function act(body) {
	const res = await svc.call('POST', '/v1/browser/act', body);
	assert.equal(res.status, 200, JSON.stringify(res.body));
	return res.body;
}

describe('security', () => {
	it('never opens a DevTools port and accepts no Chromium flags from callers', () => {
		for (const mode of ['headless', 'headful']) {
			const args = chromiumArgs(mode);
			assert.ok(!args.some((a) => a.startsWith('--remote-debugging')), args.join(' '));
		}
	});

	it(
		'runs Chromium with the DevTools protocol on a pipe, not a port',
		{ skip: process.platform !== 'linux' },
		() => {
			// The browser process's arguments (one string or NUL-separated, depending on how it was started).
			let browser = null;
			for (const pid of fs.readdirSync('/proc').filter((d) => /^\d+$/.test(d))) {
				try {
					const args = fs
						.readFileSync(`/proc/${pid}/cmdline`, 'utf8')
						.split(/[\0 ]/)
						.filter(Boolean);
					if (
						args.includes(`--user-data-dir=${svc.options.profileDir}`) &&
						!args.some((a) => a.startsWith('--type='))
					) {
						browser = args;
					}
				} catch {
					// gone or not ours
				}
			}
			assert.ok(browser, 'the Chromium process was not found');
			assert.ok(browser.includes('--remote-debugging-pipe'), browser.join(' '));
			assert.ok(
				!browser.some(
					(a) =>
						a.startsWith('--remote-debugging-port') || a.startsWith('--remote-debugging-address')
				)
			);
		}
	);

	it('listens only on an owner-only Unix socket', () => {
		assert.equal(typeof svc.server.address(), 'string');
		assert.equal(fs.statSync(svc.options.socket).mode & 0o777, 0o600);
		assert.equal(fs.statSync(path.dirname(svc.options.socket)).mode & 0o777, 0o700);
	});

	it('refuses script and data URLs', async () => {
		for (const url of [
			'javascript:alert(1)',
			'data:text/html,<script>1</script>',
			'chrome://settings',
			'not a url'
		]) {
			const res = await svc.call('POST', '/v1/browser/navigate', { url });
			assert.equal(res.status, 400, url);
			assert.equal(res.body.errorCode, 'invalid_url');
		}
		assert.equal(checkUrl('about:blank'), 'about:blank');
		assert.equal(checkUrl('https://example.com/a'), 'https://example.com/a');
	});

	it('answers bad requests with error codes', async () => {
		assert.equal(
			(await svc.call('POST', '/v1/browser/start', { mode: 'kiosk' })).body.errorCode,
			'invalid_mode'
		);
		assert.equal(
			(await svc.call('POST', '/v1/browser/act', { action: 'explode' })).body.errorCode,
			'invalid_request'
		);
		assert.equal(
			(await svc.call('POST', '/v1/browser/act', { action: 'click', ref: '../x' })).body.errorCode,
			'invalid_ref'
		);
		assert.equal((await svc.call('GET', '/v1/browser/nope')).status, 404);
	});
});

describe('lifecycle and tabs', () => {
	it('reports its state and restarts only when the mode changes', async () => {
		const again = await svc.call('POST', '/v1/browser/start', { mode: 'headless' });
		assert.deepEqual(again.body, { status: 'running' });
		const state = (await svc.call('GET', '/v1/browser/state')).body;
		assert.equal(state.running, true);
		assert.equal(state.mode, 'headless');
		assert.ok(state.tabs.length >= 1);
		assert.equal(state.tabs.filter((t) => t.active).length, 1);
	});

	it('opens, activates and closes tabs', async () => {
		await open('table.html');
		const created = (
			await svc.call('POST', '/v1/browser/tabs', { op: 'new', url: `${web.base}/form.html` })
		).body.tabs;
		const form = created.find((t) => t.active);
		assert.equal(form.title, 'Contact form');
		const table = created.find((t) => t.title === 'Quarterly sales');
		const activated = (
			await svc.call('POST', '/v1/browser/tabs', { op: 'activate', tabId: table.id })
		).body.tabs;
		assert.equal(activated.find((t) => t.active).id, table.id);
		assert.equal((await snapshot()).title, 'Quarterly sales');
		const closed = (await svc.call('POST', '/v1/browser/tabs', { op: 'close', tabId: form.id }))
			.body.tabs;
		assert.ok(!closed.some((t) => t.id === form.id));
		assert.equal(
			(await svc.call('POST', '/v1/browser/tabs', { op: 'activate', tabId: 't999' })).body
				.errorCode,
			'tab_not_found'
		);
	});

	it('follows a link that opens a new tab and says so', async () => {
		await open('download.html');
		const shot = await snapshot();
		const result = await act({
			action: 'click',
			ref: refOf(shot.snapshot, 'Open details in a new tab')
		});
		assert.equal(result.ok, true);
		assert.match(result.note, /new tab t\d+ opened/);
		assert.match(result.url, /popup-target\.html$/);
		assert.equal((await snapshot()).title, 'Details');
	});
});

describe('snapshots', () => {
	for (const [name, page] of [
		['form', 'form.html'],
		['table', 'table.html'],
		['spa', 'spa.html']
	]) {
		it(`matches the golden snapshot of the ${name} page`, async () => {
			const nav = await open(page);
			assert.equal(nav.status, 200);
			const shot = await snapshot();
			assert.match(shot.snapshot, /\[ref=(f\d+)?e\d+\]/, 'interactive nodes carry refs');
			const golden = await matchGolden(name, shot.snapshot, web.base);
			assert.ok(
				golden.matched,
				`snapshot changed (UPDATE_GOLDEN=1 rewrites it):\n${golden.actual}`
			);
		});
	}

	it('cuts long snapshots at maxChars', async () => {
		await open('form.html');
		const shot = await snapshot({ maxChars: 1000 });
		assert.equal(shot.truncated, false);
		const big = await svc.call('POST', '/v1/browser/evaluate', {
			expression:
				"document.body.insertAdjacentHTML('beforeend', Array.from({length: 400}, (_, i) => `<p><a href='#${i}'>link number ${i}</a></p>`).join('')); true"
		});
		assert.equal(big.body.ok, true);
		const cut = await snapshot({ maxChars: 1000 });
		assert.equal(cut.truncated, true);
		assert.match(cut.snapshot, /\[truncated: \d+ more characters\]$/);
		assert.ok(cut.snapshot.length < 1100);
	});
});

describe('actions', () => {
	it('fills and submits the form through refs', async () => {
		await open('form.html');
		const { snapshot: tree } = await snapshot();
		await act({ action: 'fill', ref: refOf(tree, 'textbox "Name"'), text: 'Ada' });
		await act({ action: 'type', ref: refOf(tree, 'textbox "Email"'), text: 'ada@example.com' });
		await act({ action: 'select', ref: refOf(tree, 'combobox "Topic"'), value: 'bug' });
		await act({ action: 'check', ref: refOf(tree, 'checkbox "Send me the newsletter"') });
		const sent = await act({ action: 'click', ref: refOf(tree, 'button "Send"') });
		assert.equal(sent.ok, true);
		const after = await snapshot();
		assert.match(after.snapshot, /Sent by Ada about bug \(newsletter\)/);
	});

	it('presses keys on the page and on elements', async () => {
		await open('spa.html');
		const { snapshot: tree } = await snapshot();
		const input = refOf(tree, 'textbox "New task"');
		await act({ action: 'fill', ref: input, text: 'Call Bob' });
		await act({ action: 'press', ref: input, key: 'Tab' });
		await act({ action: 'press', key: 'Enter' });
		const res = await svc.call('POST', '/v1/browser/act', { action: 'press' });
		assert.equal(res.body.errorCode, 'invalid_request');
	});

	it('drives a single-page app and sees content that appears later', async () => {
		await open('spa.html');
		let { snapshot: tree } = await snapshot();
		await act({ action: 'fill', ref: refOf(tree, 'textbox "New task"'), text: 'Buy milk' });
		await act({ action: 'click', ref: refOf(tree, 'button "Add task"') });
		await act({ action: 'click', ref: refOf(tree, 'button "Load more"') });
		await new Promise((r) => setTimeout(r, 500));
		tree = (await snapshot()).snapshot;
		assert.match(tree, /Buy milk/);
		assert.match(tree, /Loaded later/);
		const moved = await act({ action: 'click', ref: refOf(tree, 'button "Settings"') });
		assert.match(moved.url, /#settings$/);
		const settings = await snapshot();
		assert.equal(settings.title, 'Task app – settings');
		assert.match(settings.snapshot, /checkbox "Dark mode"/);
	});

	it('reports a stale ref at once instead of waiting', async () => {
		await open('form.html');
		const started = Date.now();
		const result = await act({ action: 'click', ref: 'e9999' });
		assert.equal(result.ok, false);
		assert.match(result.note, /no element 'e9999'/);
		assert.ok(Date.now() - started < 5000);
	});

	it('scrolls the page and to an element', async () => {
		await open('table.html');
		assert.equal((await act({ action: 'scroll', direction: 'down', amount: 300 })).ok, true);
		const { snapshot: tree } = await snapshot();
		assert.equal((await act({ action: 'scroll', ref: refOf(tree, 'link "Contact us"') })).ok, true);
		assert.equal(
			(await svc.call('POST', '/v1/browser/act', { action: 'scroll', direction: 'sideways' })).body
				.errorCode,
			'invalid_request'
		);
	});

	it('uploads files from the home folder only', async () => {
		await open('upload.html');
		const file = path.join(svc.options.workspace, 'notes.txt');
		await fsp.writeFile(file, 'hello');
		let { snapshot: tree } = await snapshot();
		const uploaded = await act({
			action: 'upload',
			ref: refOf(tree, 'button "Attachment"'),
			paths: ['notes.txt']
		});
		assert.equal(uploaded.ok, true, uploaded.note);
		assert.match((await snapshot()).snapshot, /Chosen: notes\.txt \(5 bytes\)/);

		// A button that opens the file dialog.
		await open('upload.html');
		tree = (await snapshot()).snapshot;
		const viaDialog = await act({
			action: 'upload',
			ref: refOf(tree, 'button "Choose with a dialog"'),
			paths: [file]
		});
		assert.equal(viaDialog.ok, true, viaDialog.note);
		assert.match((await snapshot()).snapshot, /Chosen: notes\.txt/);

		const outside = await svc.call('POST', '/v1/browser/act', {
			action: 'upload',
			ref: refOf(tree, 'button "Attachment"'),
			paths: ['/etc/hostname']
		});
		assert.equal(outside.status, 400);
		assert.equal(outside.body.errorCode, 'path_outside_home');
		const missing = await svc.call('POST', '/v1/browser/act', {
			action: 'upload',
			ref: refOf(tree, 'button "Attachment"'),
			paths: ['nope.txt']
		});
		assert.equal(missing.body.errorCode, 'file_not_found');
		const escape = path.join(svc.options.workspace, 'escape');
		fs.symlinkSync('/etc/hostname', escape);
		const linked = await svc.call('POST', '/v1/browser/act', {
			action: 'upload',
			ref: refOf(tree, 'button "Attachment"'),
			paths: ['escape']
		});
		assert.equal(linked.body.errorCode, 'path_outside_home');
	});
});

describe('screenshots and evaluate', () => {
	it('takes PNG screenshots of the viewport, the full page and an element', async () => {
		await open('table.html');
		const { snapshot: tree } = await snapshot();
		for (const body of [{}, { fullPage: true }, { ref: refOf(tree, 'table "Sales by region') }]) {
			const res = await svc.call('POST', '/v1/browser/screenshot', body);
			assert.equal(res.status, 200);
			assert.equal(res.type, 'image/png');
			assert.ok(res.body.subarray(0, 4).equals(PNG));
		}
	});

	it('evaluates expressions and caps results at 100 KB', async () => {
		await open('table.html');
		const ok = (
			await svc.call('POST', '/v1/browser/evaluate', {
				expression: "[...document.querySelectorAll('td')].map(td => td.textContent)"
			})
		).body;
		assert.deepEqual(JSON.parse(ok.result), ['120', '135', '98', '110', '143', '151']);
		const failed = (await svc.call('POST', '/v1/browser/evaluate', { expression: 'notDefined.x' }))
			.body;
		assert.equal(failed.ok, false);
		assert.match(failed.error, /notDefined/);
		const big = (
			await svc.call('POST', '/v1/browser/evaluate', { expression: "'x'.repeat(300000)" })
		).body;
		assert.equal(big.truncated, true);
		assert.equal(Buffer.byteLength(big.result), 100 * 1024);
		assert.equal(big.totalBytes, 300002);
	});
});

describe('downloads', () => {
	it('saves a clicked download into workspace/downloads', async () => {
		await open('download.html');
		const { snapshot: tree } = await snapshot();
		const res = await svc.call('POST', '/v1/browser/download', {
			ref: refOf(tree, 'link "Download the report"')
		});
		assert.equal(res.status, 200, JSON.stringify(res.body));
		assert.equal(res.body.path, path.join(fs.realpathSync(svc.options.downloadsDir), 'report.csv'));
		assert.match(await fsp.readFile(res.body.path, 'utf8'), /North,120,135/);
	});

	it('downloads a URL with a hostile file name without leaving the folder', async () => {
		const dir = fs.realpathSync(svc.options.downloadsDir);
		const first = await svc.call('POST', '/v1/browser/download', {
			url: `${web.base}/attachment/files/report.csv`
		});
		assert.equal(first.status, 200, JSON.stringify(first.body));
		assert.equal(path.dirname(first.body.path), dir);
		assert.equal(path.basename(first.body.path), '_.._report.csv');
		const second = await svc.call('POST', '/v1/browser/download', {
			url: `${web.base}/files/report.csv`
		});
		assert.equal(path.dirname(second.body.path), dir);
		assert.notEqual(second.body.path, first.body.path);
		assert.equal(
			(await svc.call('POST', '/v1/browser/download', { url: 'javascript:1' })).body.errorCode,
			'invalid_url'
		);
		assert.equal(
			(await svc.call('POST', '/v1/browser/download', {})).body.errorCode,
			'invalid_request'
		);
		assert.equal(
			(await svc.call('POST', '/v1/browser/download', { url: `${web.base}/missing.bin` })).body
				.errorCode,
			'download_failed'
		);
	});

	it('refuses a downloads folder that links out of the workspace', async () => {
		const other = await startService();
		try {
			await other.call('POST', '/v1/browser/start', { mode: 'headless' });
			fs.symlinkSync('/tmp', other.options.downloadsDir);
			const res = await other.call('POST', '/v1/browser/download', {
				url: `${web.base}/files/report.csv`
			});
			assert.equal(res.body.errorCode, 'invalid_downloads_folder');
		} finally {
			await other.dispose();
		}
	});

	it('sanitizes file names', () => {
		assert.equal(safeFileName('../../etc/passwd'), '_.._etc_passwd');
		assert.equal(safeFileName('a\u0000b\nc.txt'), 'a_b_c.txt');
		assert.equal(safeFileName(''), 'download');
		assert.equal(safeFileName('...'), 'download');
		assert.equal(safeFileName('x'.repeat(300) + '.pdf').length, 200);
		assert.equal(fileNameFrom('attachment; filename="r.csv"', 'http://h/x'), 'r.csv');
		assert.equal(
			fileNameFrom("attachment; filename*=UTF-8''r%C3%A9sum%C3%A9.pdf", 'http://h/x'),
			'résumé.pdf'
		);
		assert.equal(fileNameFrom(undefined, 'http://h/a/b/data%20set.zip?x=1'), 'data set.zip');
	});
});

describe('profile', () => {
	it('keeps cookies and storage across restarts', async () => {
		await open('table.html');
		await svc.call('POST', '/v1/browser/evaluate', {
			expression:
				"localStorage.setItem('otomo', 'kept'); document.cookie = 'session=abc; max-age=3600'; true"
		});
		assert.equal((await svc.call('POST', '/v1/browser/stop')).status, 204);
		assert.equal((await svc.call('GET', '/v1/browser/state')).body.running, false);
		assert.equal(
			(await svc.call('POST', '/v1/browser/snapshot', {})).body.errorCode,
			'browser_not_running'
		);
		await svc.call('POST', '/v1/browser/start', { mode: 'headless' });
		await open('table.html');
		const kept = (
			await svc.call('POST', '/v1/browser/evaluate', {
				expression: "[localStorage.getItem('otomo'), document.cookie]"
			})
		).body;
		assert.deepEqual(JSON.parse(kept.result), ['kept', 'session=abc']);
	});
});

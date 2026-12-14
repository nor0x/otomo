// Test helpers: a static server for tests/fixtures/web/ and a client for the service's Unix socket.

import http from 'node:http';
import fs from 'node:fs';
import fsp from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startServer } from '../server.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const fixturesDir =
	process.env.OTOMO_WEB_FIXTURES || path.resolve(here, '../../../tests/fixtures/web');

const types = { '.html': 'text/html; charset=utf-8', '.csv': 'text/csv', '.txt': 'text/plain' };

/** Serves the fixture pages on 127.0.0.1; `/attachment/<name>` adds Content-Disposition: attachment. */
export async function startFixtureServer() {
	const server = http.createServer(async (req, res) => {
		const url = new URL(req.url, 'http://x');
		let rel = decodeURIComponent(url.pathname);
		let attachment = false;
		if (rel.startsWith('/attachment/')) {
			attachment = true;
			rel = rel.slice('/attachment'.length);
		}
		const file = path.join(fixturesDir, path.normalize(rel));
		if (!file.startsWith(fixturesDir + path.sep)) {
			res.writeHead(403).end();
			return;
		}
		try {
			const data = await fsp.readFile(file);
			const headers = { 'Content-Type': types[path.extname(file)] ?? 'application/octet-stream' };
			if (attachment) {
				headers['Content-Disposition'] = `attachment; filename="../../${path.basename(file)}"`;
			}
			res.writeHead(200, headers).end(data);
		} catch {
			res.writeHead(404).end('not found');
		}
	});
	await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
	const base = `http://127.0.0.1:${server.address().port}`;
	return { base, close: () => new Promise((resolve) => server.close(resolve)) };
}

/** A service on a socket in a fresh temp home (profile, workspace, downloads). */
export async function startService({ display } = {}) {
	const home = await fsp.mkdtemp(path.join(os.tmpdir(), 'otomo-browser-'));
	await fsp.mkdir(path.join(home, 'workspace'), { recursive: true });
	const options = {
		socket: path.join(home, '.otomo', 'browser', 'browser.sock'),
		profileDir: path.join(home, '.otomo', 'browser', 'profile'),
		home,
		workspace: path.join(home, 'workspace'),
		downloadsDir: path.join(home, 'workspace', 'downloads'),
		executablePath: process.env.OTOMO_CHROMIUM || undefined,
		display
	};
	const running = await startServer(options, () => {});
	return {
		...running,
		home,
		options,
		call: (method, route, body) => request(options.socket, method, route, body),
		dispose: async () => {
			await running.close();
			fs.rmSync(home, { recursive: true, force: true });
		}
	};
}

/** One request over the Unix socket; JSON in, JSON (or bytes) out. */
export function request(socketPath, method, route, body) {
	return new Promise((resolve, reject) => {
		const data = body === undefined ? null : Buffer.from(JSON.stringify(body));
		const req = http.request(
			{
				socketPath,
				method,
				path: route,
				headers: data ? { 'Content-Type': 'application/json', 'Content-Length': data.length } : {}
			},
			(res) => {
				const chunks = [];
				res.on('data', (c) => chunks.push(c));
				res.on('end', () => {
					const buffer = Buffer.concat(chunks);
					const type = res.headers['content-type'] ?? '';
					resolve({
						status: res.statusCode,
						type,
						body: type.startsWith('application/json') ? JSON.parse(buffer.toString('utf8')) : buffer
					});
				});
			}
		);
		req.on('error', reject);
		if (data) {
			req.write(data);
		}
		req.end();
	});
}

/** Golden snapshot files with the fixture server's port replaced; UPDATE_GOLDEN=1 rewrites them. */
export async function matchGolden(name, actual, base) {
	// Refs get a frame prefix after navigations (`f2e5`); the goldens keep the element part only.
	const normalized =
		actual
			.replaceAll(base, 'http://fixtures')
			.replace(/\[ref=f\d+e(\d+)\]/g, '[ref=e$1]')
			.trimEnd() + '\n';
	const file = path.join(fixturesDir, 'snapshots', `${name}.yaml`);
	if (process.env.UPDATE_GOLDEN === '1' || !fs.existsSync(file)) {
		await fsp.writeFile(file, normalized);
		return { matched: true, written: true };
	}
	const expected = await fsp.readFile(file, 'utf8');
	return { matched: expected === normalized, expected, actual: normalized };
}

/** The ref of the first snapshot line that contains `text`. */
export function refOf(snapshot, text) {
	const line = snapshot.split('\n').find((l) => l.includes(text) && l.includes('[ref='));
	if (!line) {
		throw new Error(`No ref for '${text}' in:\n${snapshot}`);
	}
	return /\[ref=([a-z0-9]+)\]/.exec(line)[1];
}

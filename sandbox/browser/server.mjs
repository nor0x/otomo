#!/usr/bin/env node
// otomo-browser (spec 10 §5.1): an HTTP server on a Unix socket that sandboxd forwards `/v1/browser/*` to. It never
// listens on TCP: only processes of the sandbox user can reach the socket (mode 0600 in a 0700 folder), and sandboxd's
// token guards the way in from outside. Settings come from the environment:
//   OTOMO_BROWSER_SOCKET     socket path (default ~/.otomo/browser/browser.sock)
//   OTOMO_BROWSER_PROFILE    persistent profile (default ~/.otomo/browser/profile)
//   OTOMO_BROWSER_DOWNLOADS  downloads folder (default ~/workspace/downloads)
//   OTOMO_CHROMIUM           Chromium executable (default: Playwright's own)
//   DISPLAY                  the X display for headful mode (sandboxd starts Xvfb on :99)

import http from 'node:http';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { BrowserError, BrowserService } from './browser.mjs';

const MAX_BODY_BYTES = 1024 * 1024;

export function defaultOptions(env = process.env) {
	const home = env.HOME || os.homedir();
	const state = path.join(home, '.otomo', 'browser');
	return {
		socket: env.OTOMO_BROWSER_SOCKET || path.join(state, 'browser.sock'),
		profileDir: env.OTOMO_BROWSER_PROFILE || path.join(state, 'profile'),
		home,
		workspace: path.join(home, 'workspace'),
		downloadsDir: env.OTOMO_BROWSER_DOWNLOADS || path.join(home, 'workspace', 'downloads'),
		executablePath: env.OTOMO_CHROMIUM || undefined,
		display: env.DISPLAY || undefined
	};
}

function send(res, status, body) {
	const data = Buffer.from(JSON.stringify(body));
	res.writeHead(status, { 'Content-Type': 'application/json', 'Content-Length': data.length });
	res.end(data);
}

async function readJson(req) {
	const chunks = [];
	let size = 0;
	for await (const chunk of req) {
		size += chunk.length;
		if (size > MAX_BODY_BYTES) {
			throw new BrowserError(413, 'request_too_large', 'The request body is too large.');
		}
		chunks.push(chunk);
	}
	if (size === 0) {
		return {};
	}
	try {
		const value = JSON.parse(Buffer.concat(chunks).toString('utf8'));
		if (value === null || typeof value !== 'object' || Array.isArray(value)) {
			throw new Error('not an object');
		}
		return value;
	} catch {
		throw new BrowserError(400, 'invalid_request', 'The request body is not a JSON object.');
	}
}

/** Routes of `/v1/browser/*`; each one runs alone (see `BrowserService.serial`). */
export function createHandler(service) {
	const routes = {
		'POST /v1/browser/start': (b) => service.start(b.mode),
		'POST /v1/browser/stop': async () => {
			await service.stop();
			return null;
		},
		'GET /v1/browser/state': () => service.state(),
		'POST /v1/browser/navigate': (b) => service.navigate(b),
		'POST /v1/browser/snapshot': (b) => service.snapshot(b),
		'POST /v1/browser/act': (b) => service.act(b),
		'POST /v1/browser/screenshot': (b) => service.screenshot(b),
		'POST /v1/browser/tabs': (b) => service.tabs(b),
		'POST /v1/browser/evaluate': (b) => service.evaluate(b),
		'POST /v1/browser/download': (b) => service.download(b)
	};
	return async (req, res) => {
		const route = routes[`${req.method} ${(req.url ?? '').split('?')[0]}`];
		if (!route) {
			send(res, 404, { errorCode: 'not_found', message: 'Unknown browser endpoint.' });
			return;
		}
		try {
			const body = req.method === 'POST' ? await readJson(req) : {};
			const result = await service.serial(() => route(body));
			if (result === null) {
				res.writeHead(204).end();
			} else if (Buffer.isBuffer(result)) {
				res
					.writeHead(200, { 'Content-Type': 'image/png', 'Content-Length': result.length })
					.end(result);
			} else {
				send(res, 200, result);
			}
		} catch (error) {
			if (error instanceof BrowserError) {
				send(res, error.status, { errorCode: error.errorCode, message: error.message });
			} else {
				const message = error instanceof Error ? error.message.split('\n')[0] : String(error);
				service.log(`request failed: ${message}`);
				send(res, 500, { errorCode: 'browser_error', message });
			}
		}
	};
}

/** Starts the service on its socket; resolves when it listens. */
export async function startServer(
	options = defaultOptions(),
	log = (m) => process.stderr.write(`otomo-browser: ${m}\n`)
) {
	const service = new BrowserService({ ...options, log });
	fs.mkdirSync(path.dirname(options.socket), { recursive: true, mode: 0o700 });
	fs.chmodSync(path.dirname(options.socket), 0o700);
	fs.rmSync(options.socket, { force: true });
	const server = http.createServer(createHandler(service));
	await new Promise((resolve, reject) => {
		server.once('error', reject);
		// The socket is created with this umask: owner-only.
		const previous = process.umask(0o177);
		server.listen(options.socket, () => {
			process.umask(previous);
			resolve();
		});
	});
	fs.chmodSync(options.socket, 0o600);
	log(`listening on ${options.socket}`);
	const close = async () => {
		await service.stop();
		await new Promise((resolve) => server.close(() => resolve()));
		fs.rmSync(options.socket, { force: true });
	};
	return { server, service, close };
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
	const { close } = await startServer();
	for (const signal of ['SIGTERM', 'SIGINT']) {
		process.once(signal, () => {
			close().finally(() => process.exit(0));
		});
	}
}

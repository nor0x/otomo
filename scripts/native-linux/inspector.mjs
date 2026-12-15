// A minimal client for WebKitGTK's remote inspector (WEBKIT_INSPECTOR_HTTP_SERVER), as docs/guides/native-testing.md §4
// describes: one WebSocket per inspected page, every protocol message wrapped in Target.sendMessageToTarget for the
// page's current target (a navigation can swap the target). No npm packages: Node's own WebSocket.

/** Masks tokens and access_token query values, which console messages can contain (D37). */
export function mask(text) {
	return String(text)
		.replace(/(access_token=)[^&\s'"]+/g, '$1…')
		.replace(/\bot[eds]_[A-Za-z0-9_-]{8,}/g, (m) => m.slice(0, 4) + '…');
}

export class Inspector {
	#ws;
	#outerId = 1;
	#innerId = 1;
	#pending = new Map();
	#targetWaiters = [];
	target = null;
	/** Console messages (masked) since the connection was made. */
	console = [];
	/**
	 * Network events since {@link enableNetwork} (NA-09): `{ at, kind: 'socket' | 'frame' | 'request', text }`, where
	 * text is the WebSocket URL, the sent frame or the request's method and URL, masked.
	 */
	network = [];
	#network = false;

	/**
	 * Connects to the page the inspector lists for <origin>. The socket path comes from the inspector's target list
	 * (`/socket/<connection>/<target>/WebPage`): the numbers are not always 1/1.
	 */
	static async connect(port, { origin = 'app://0.0.0.1', timeoutMs = 60_000 } = {}) {
		const deadline = Date.now() + timeoutMs;
		let lastError;
		while (Date.now() < deadline) {
			try {
				const socket = await Inspector.#socketPath(port, origin);
				const ws = await open(`ws://127.0.0.1:${port}${socket}`);
				const inspector = new Inspector(ws);
				try {
					await inspector.#waitForTarget(5000);
				} catch (e) {
					ws.close();
					throw e;
				}
				return inspector;
			} catch (e) {
				lastError = e;
				await sleep(500);
			}
		}
		throw new Error(`the remote inspector on port ${port} did not answer: ${lastError?.message ?? lastError}`);
	}

	/** The inspector's target list (HTML), for diagnostics. */
	static async targets(port) {
		const response = await fetch(`http://127.0.0.1:${port}/`, { signal: AbortSignal.timeout(3000) });
		const html = await response.text();
		return [...html.matchAll(/<div class="targeturl">([^<]*)<\/div>.*?(\/socket\/\d+\/\d+\/WebPage)/g)].map((m) => ({
			url: m[1],
			socket: m[2]
		}));
	}

	static async #socketPath(port, origin) {
		const targets = await Inspector.targets(port);
		const page = targets.findLast((t) => t.url.startsWith(origin));
		if (!page) throw new Error(`no inspectable page on ${origin} (targets: ${JSON.stringify(targets.map((t) => mask(t.url)))})`);
		return page.socket;
	}

	constructor(ws) {
		this.#ws = ws;
		ws.addEventListener('message', (event) => this.#onMessage(JSON.parse(event.data)));
	}

	close() {
		this.#ws.close();
	}

	async send(method, params = {}, { timeoutMs = 15_000 } = {}) {
		const target = this.target ?? (await this.#waitForTarget(timeoutMs));
		const id = this.#innerId++;
		const message = JSON.stringify({ id, method, params });
		const reply = new Promise((resolve, reject) => {
			const timer = setTimeout(() => {
				this.#pending.delete(id);
				reject(new Error(`${method} timed out`));
			}, timeoutMs);
			this.#pending.set(id, { resolve, reject, timer });
		});
		this.#ws.send(
			JSON.stringify({
				id: this.#outerId++,
				method: 'Target.sendMessageToTarget',
				params: { targetId: target, message }
			})
		);
		return reply;
	}

	/** Evaluates an expression in the page and returns its value (awaiting a Promise). */
	async evaluate(expression, options) {
		const evaluated = await this.send('Runtime.evaluate', { expression, returnByValue: false }, options);
		if (evaluated.wasThrown) throw new Error(`evaluation threw: ${mask(evaluated.result?.description)}`);
		let result = evaluated.result;
		if (result.type === 'object' && result.className === 'Promise') {
			const awaited = await this.send(
				'Runtime.awaitPromise',
				{ promiseObjectId: result.objectId, returnByValue: true },
				options
			);
			if (awaited.wasThrown) throw new Error(`promise rejected: ${mask(awaited.result?.description)}`);
			return awaited.result.value;
		}
		if (result.type === 'object' && result.objectId) {
			const byValue = await this.send('Runtime.evaluate', { expression, returnByValue: true }, options);
			result = byValue.result;
		}
		return result.value;
	}

	/** Evaluates <expression> until it is truthy; returns its value. Navigation errors are retried. */
	async waitFor(expression, { timeoutMs = 60_000, what = expression } = {}) {
		const deadline = Date.now() + timeoutMs;
		let last;
		while (Date.now() < deadline) {
			try {
				const value = await this.evaluate(expression, { timeoutMs: 5000 });
				if (value) return value;
				last = value;
			} catch (e) {
				last = e.message;
			}
			await sleep(250);
		}
		throw new Error(`timed out waiting for ${what} (last: ${mask(JSON.stringify(last))})`);
	}

	async enableConsole() {
		await this.send('Console.enable');
	}

	async enableNetwork() {
		this.#network = true;
		await this.send('Network.enable');
	}

	#waitForTarget(timeoutMs) {
		if (this.target) return Promise.resolve(this.target);
		return new Promise((resolve, reject) => {
			const timer = setTimeout(() => reject(new Error('no page target')), timeoutMs);
			this.#targetWaiters.push((target) => {
				clearTimeout(timer);
				resolve(target);
			});
		});
	}

	#setTarget(target) {
		this.target = target;
		for (const waiter of this.#targetWaiters.splice(0)) waiter(target);
	}

	#onMessage(message) {
		switch (message.method) {
			case 'Target.targetCreated': {
				const info = message.params.targetInfo;
				if (info.type === 'page' && !info.isProvisional) this.#setTarget(info.targetId);
				break;
			}
			case 'Target.didCommitProvisionalTarget':
				this.#setTarget(message.params.newTargetId);
				// The console domain is per target: enable it on the new one too.
				void this.send('Console.enable').catch(() => {});
				if (this.#network) void this.send('Network.enable').catch(() => {});
				break;
			case 'Target.targetDestroyed':
				if (message.params.targetId === this.target) this.target = null;
				break;
			case 'Target.dispatchMessageFromTarget': {
				const inner = JSON.parse(message.params.message);
				if (inner.id !== undefined) {
					const pending = this.#pending.get(inner.id);
					if (!pending) return;
					this.#pending.delete(inner.id);
					clearTimeout(pending.timer);
					if (inner.error) pending.reject(new Error(mask(inner.error.message)));
					else pending.resolve(inner.result);
				} else if (inner.method === 'Console.messageAdded') {
					const m = inner.params.message;
					this.console.push(mask(`${m.level}: ${m.text}${m.url ? ` (${m.url})` : ''}`));
				} else if (inner.method === 'Network.webSocketCreated') {
					this.network.push({ at: Date.now(), kind: 'socket', text: mask(inner.params.url) });
				} else if (inner.method === 'Network.webSocketFrameSent') {
					this.network.push({ at: Date.now(), kind: 'frame', text: mask(inner.params.response?.payloadData ?? '') });
				} else if (inner.method === 'Network.requestWillBeSent') {
					const r = inner.params.request;
					this.network.push({ at: Date.now(), kind: 'request', text: mask(`${r.method} ${r.url}`) });
				}
				break;
			}
		}
	}
}

function open(url) {
	return new Promise((resolve, reject) => {
		const ws = new WebSocket(url);
		ws.addEventListener('open', () => resolve(ws), { once: true });
		ws.addEventListener('error', () => reject(new Error(`cannot open ${url}`)), { once: true });
	});
}

export function sleep(ms) {
	return new Promise((resolve) => setTimeout(resolve, ms));
}

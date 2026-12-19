/*
 * otomo-block.js — the SDK of home script blocks (spec 26 §5.6, homeApi 1). MIT licensed.
 *
 * The host inlines this file into every script block frame. A block runs in a sandboxed frame without network; it
 * talks to the host with postMessage objects { otomo: 1, type, ... } through this API:
 *
 *   otomo.ready()                         tell the host the block listens; it answers with `init`
 *   otomo.on(type, fn) -> off             'init' | 'data' | 'theme' | 'visibility'
 *   otomo.data / otomo.options            the declared scopes and the block's options
 *   otomo.asset(path) -> Promise<url>     a blob: URL of a file of the block's pack (assets/…)
 *   otomo.storage.get() / .set(value)     JSON kept per block instance and user (64 KB)
 *   otomo.intent(name, args) -> Promise   navigate, compose, openUrl, copy, notify (if the manifest declares it)
 *   otomo.resize(height)                  the block's height in pixels, for blocks of natural height
 *
 * Theme tokens are also CSS variables `--otomo-<token>` on the root element, and `data-scheme` is `light` or `dark`.
 */
(function () {
	'use strict';
	var host = window.parent;
	var handlers = { init: [], data: [], theme: [], visibility: [] };
	var pending = new Map();
	var next = 1;
	var state = {
		data: {},
		options: {},
		tokens: {},
		scheme: 'light',
		visible: true,
		instanceId: null
	};

	function post(type, body) {
		var message = Object.assign({}, body || {}, { otomo: 1, type: type });
		host.postMessage(message, '*');
	}

	function request(type, body) {
		var requestId = String(next++);
		return new Promise(function (resolve, reject) {
			pending.set(requestId, { resolve: resolve, reject: reject });
			post(type, Object.assign({}, body || {}, { requestId: requestId }));
		});
	}

	function emit(type, value) {
		handlers[type].forEach(function (fn) {
			try {
				fn(value);
			} catch (error) {
				console.error(error);
			}
		});
	}

	function applyTheme(tokens, scheme) {
		var root = document.documentElement;
		Object.keys(tokens || {}).forEach(function (name) {
			root.style.setProperty('--otomo-' + name, String(tokens[name]));
		});
		root.setAttribute('data-scheme', scheme === 'dark' ? 'dark' : 'light');
		root.style.colorScheme = scheme === 'dark' ? 'dark' : 'light';
		state.tokens = tokens || {};
		state.scheme = scheme;
	}

	function settle(requestId, ok, value, error) {
		var entry = pending.get(requestId);
		if (!entry) return;
		pending.delete(requestId);
		if (ok) entry.resolve(value);
		else entry.reject(new Error(error || 'refused'));
	}

	window.addEventListener('message', function (event) {
		if (event.source !== host) return;
		var m = event.data;
		if (!m || m.otomo !== 1 || typeof m.type !== 'string') return;
		switch (m.type) {
			case 'init':
				state.instanceId = m.instanceId;
				state.options = m.options || {};
				state.data = m.data || {};
				state.visible = true;
				applyTheme(m.tokens, m.scheme);
				emit('init', m);
				break;
			case 'data':
				state.data[m.scope] = m.value;
				emit('data', { scope: m.scope, value: m.value });
				break;
			case 'theme':
				applyTheme(m.tokens, m.scheme);
				emit('theme', { tokens: m.tokens, scheme: m.scheme });
				break;
			case 'visibility':
				state.visible = !!m.visible;
				emit('visibility', { visible: state.visible });
				break;
			case 'asset':
				settle(m.requestId, true, URL.createObjectURL(new Blob([m.bytes], { type: m.mediaType })));
				break;
			case 'storage':
				settle(m.requestId, true, m.value === undefined ? null : m.value);
				break;
			case 'result':
				settle(m.requestId, !!m.ok, m.value, m.error);
				break;
		}
	});

	var otomo = {
		homeApi: 1,
		ready: function () {
			post('ready');
		},
		on: function (type, fn) {
			if (!handlers[type] || typeof fn !== 'function') throw new Error('Unknown event: ' + type);
			handlers[type].push(fn);
			return function () {
				handlers[type] = handlers[type].filter(function (h) {
					return h !== fn;
				});
			};
		},
		get data() {
			return state.data;
		},
		get options() {
			return state.options;
		},
		get tokens() {
			return state.tokens;
		},
		get scheme() {
			return state.scheme;
		},
		get visible() {
			return state.visible;
		},
		asset: function (path) {
			return request('asset', { path: String(path) });
		},
		storage: {
			get: function () {
				return request('storage.get');
			},
			set: function (value) {
				return request('storage.set', { value: value });
			}
		},
		intent: function (name, args) {
			return request('intent', { intent: String(name), args: args || {} });
		},
		resize: function (height) {
			post('resize', { height: Math.max(0, Math.round(Number(height) || 0)) });
		}
	};
	Object.freeze(otomo.storage);
	Object.defineProperty(window, 'otomo', { value: Object.freeze(otomo), enumerable: true });
})();

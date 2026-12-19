import { describe, expect, it } from 'vitest';
import { ApiError } from '#lib/api/errors.ts';
import type { HubEvent } from '#lib/realtime/hub.svelte.ts';
import type { PreferenceKey, PreferenceWithEtag } from '#lib/api/preferences.ts';
import { PreferenceDoc, type PreferenceApi } from './preference-doc.svelte.ts';
import {
	accentHue,
	hexHue,
	isCustomAccent,
	normalizeAppearance,
	normalizeChat,
	readLegacyAppearance,
	legacyStorageKey,
	modeStorageKey
} from './preferences.svelte.ts';

type Doc = { a: number; b: string };
const normalize = (v: unknown): Doc => {
	const value = (v ?? {}) as Partial<Doc>;
	return { a: typeof value.a === 'number' ? value.a : 0, b: value.b ?? 'x' };
};

/** A server with one document and a stamp, answering like the preference endpoints. */
function fakeServer(initial: Doc | null = null) {
	const state: { value: Doc | null; stamp: number; puts: number } = {
		value: initial,
		stamp: initial ? 1 : 0,
		puts: 0
	};
	const answer = (): PreferenceWithEtag<never> => ({
		value: (state.value ?? normalize(undefined)) as never,
		isDefault: state.value === null,
		etag: `"${state.stamp}"`
	});
	const api: PreferenceApi = {
		get: <T>() => Promise.resolve(answer() as PreferenceWithEtag<T>),
		put: <T>(_key: PreferenceKey, etag: string, value: T) => {
			state.puts++;
			if (etag !== `"${state.stamp}"`)
				return Promise.reject(
					new ApiError({ status: 412, errorCode: 'concurrency_conflict', title: 'Conflict' })
				);
			state.value = value as Doc;
			state.stamp++;
			return Promise.resolve(answer() as PreferenceWithEtag<T>);
		}
	};
	return { state, api };
}

function fakeHub() {
	const handlers = new Map<string, (event: HubEvent) => void>();
	let resynced: (() => void) | undefined;
	return {
		on: <T>(type: string, handler: (event: HubEvent<T>) => void) => {
			handlers.set(type, handler as (event: HubEvent) => void);
			return () => void handlers.delete(type);
		},
		onResynced: (handler: () => void) => {
			resynced = handler;
			return () => (resynced = undefined);
		},
		emit: (type: string, data: unknown) =>
			handlers.get(type)?.({ id: '1', type, ts: '', topic: 'workspace', data }),
		resync: () => resynced?.()
	};
}

describe('PreferenceDoc', () => {
	it('shows defaults, loads, and saves changes with the latest ETag', async () => {
		const server = fakeServer();
		const doc = new PreferenceDoc<Doc>('chat', normalize, server.api);
		expect(doc.value).toEqual({ a: 0, b: 'x' });
		await doc.load();
		expect(doc.isDefault).toBe(true);

		const first = doc.change((d) => ({ ...d, a: 1 }));
		const second = doc.change((d) => ({ ...d, b: 'y' }));
		expect(doc.value).toEqual({ a: 1, b: 'y' }); // applied at once
		await Promise.all([first, second]);
		expect(server.state.value).toEqual({ a: 1, b: 'y' });
		// Both changes were made before the first save went out, so it carried both.
		expect(server.state.puts).toBe(1);
		expect(doc.etag).toBe('"1"');
		expect(doc.isDefault).toBe(false);
	});

	it('keeps a change made while the previous save is out, and saves it too', async () => {
		const server = fakeServer();
		// The server answers the first PUT only when told to.
		let release!: () => void;
		const held = new Promise<void>((resolve) => (release = resolve));
		const put = server.api.put.bind(server.api);
		let calls = 0;
		server.api.put = async (key, etag, value) => {
			const answer = put(key, etag, value);
			if (++calls === 1) await held;
			return answer;
		};
		const doc = new PreferenceDoc<Doc>('chat', normalize, server.api);
		await doc.load();

		const first = doc.change((d) => ({ ...d, a: 1 }));
		await Promise.resolve();
		const second = doc.change((d) => ({ ...d, b: 'y' }));
		release();
		await first;
		// The first save's answer (without b) must not hide the second change.
		expect(doc.value).toEqual({ a: 1, b: 'y' });
		await second;
		expect(server.state.value).toEqual({ a: 1, b: 'y' });
		expect(doc.value).toEqual({ a: 1, b: 'y' });
	});

	it('drops a change the server refuses and shows the server’s copy', async () => {
		const server = fakeServer({ a: 1, b: 'x' });
		server.api.put = () =>
			Promise.reject(new ApiError({ status: 422, errorCode: 'invalid_preference', title: 'No' }));
		const doc = new PreferenceDoc<Doc>('chat', normalize, server.api);
		await doc.load();
		await expect(doc.change((d) => ({ ...d, a: 7 }))).rejects.toBeInstanceOf(ApiError);
		expect(doc.value).toEqual({ a: 1, b: 'x' });
		expect(doc.error).toBe('No');
	});

	it('applies the change again on top of another client’s save after a conflict', async () => {
		const server = fakeServer({ a: 1, b: 'x' });
		const doc = new PreferenceDoc<Doc>('chat', normalize, server.api);
		await doc.load();
		// Another client saves b = 'other'.
		server.state.value = { a: 1, b: 'other' };
		server.state.stamp++;

		await doc.change((d) => ({ ...d, a: 5 }));
		expect(server.state.value).toEqual({ a: 5, b: 'other' });
		expect(doc.value).toEqual({ a: 5, b: 'other' });
	});

	it('reloads on preferences.updated for its key and after reconnects', async () => {
		const server = fakeServer({ a: 1, b: 'x' });
		const doc = new PreferenceDoc<Doc>('chat', normalize, server.api);
		const hub = fakeHub();
		const stop = doc.follow(hub);
		await doc.load();

		server.state.value = { a: 9, b: 'x' };
		server.state.stamp++;
		hub.emit('preferences.updated', { key: 'layout' });
		await Promise.resolve();
		expect(doc.value.a).toBe(1);
		hub.emit('preferences.updated', { key: 'chat' });
		await expect.poll(() => doc.value.a).toBe(9);

		server.state.value = { a: 10, b: 'x' };
		server.state.stamp++;
		hub.resync();
		await expect.poll(() => doc.value.a).toBe(10);
		stop();
	});
});

describe('appearance and chat documents', () => {
	it('fill missing or invalid values with the defaults', () => {
		expect(normalizeAppearance({ accent: 'rose', fontSize: 99, theme: 'neon' })).toMatchObject({
			accent: 'rose',
			fontSize: 16,
			theme: 'system',
			codeTheme: 'github'
		});
		expect(normalizeChat({ enterToSend: false, toolCards: 'huge' })).toMatchObject({
			enterToSend: false,
			toolCards: 'compact',
			defaultSubmitMode: 'steer'
		});
	});

	it('keep a custom accent color in lower case and an avatar look', () => {
		expect(normalizeAppearance({ accent: '#4F46E5', avatarLook: 'mono' })).toMatchObject({
			accent: '#4f46e5',
			avatarLook: 'mono'
		});
		expect(normalizeAppearance({ accent: '#4f4', avatarLook: 'sketch' })).toMatchObject({
			accent: 'violet',
			avatarLook: 'shaded'
		});
		expect(normalizeAppearance({ accent: 'magenta' }).accent).toBe('violet');
	});

	it('build the palette from a custom color’s OKLCH hue', () => {
		expect(hexHue('#ff0000')).toBeCloseTo(29.2, 0);
		expect(hexHue('#00ff00')).toBeCloseTo(142.5, 0);
		expect(hexHue('#0000ff')).toBeCloseTo(264.1, 0);
		expect(accentHue('#0000ff')).toBe(hexHue('#0000ff'));
		expect(accentHue('teal')).toBe(185);
		expect(isCustomAccent('#abcdef')).toBe(true);
		expect(isCustomAccent('#ABCDEF')).toBe(false);
		expect(isCustomAccent('teal')).toBe(false);
	});

	it('read the values UI-01 kept on the device, once', () => {
		const storage = new Map<string, string>([
			[
				legacyStorageKey,
				JSON.stringify({ accent: 'green', density: 'compact', rightPanelWidth: 500.4 })
			],
			[modeStorageKey, 'dark']
		]);
		const get = { getItem: (k: string) => storage.get(k) ?? null };
		expect(readLegacyAppearance(get)).toEqual({
			accent: 'green',
			density: 'compact',
			rightPanelWidth: 500,
			theme: 'dark'
		});
		expect(readLegacyAppearance({ getItem: () => null })).toBeNull();
		expect(readLegacyAppearance({ getItem: (k) => (k === modeStorageKey ? 'system' : null) })).toBe(
			null
		);
	});
});

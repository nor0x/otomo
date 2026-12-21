import { describe, expect, it } from 'vitest';
import {
	bannerShown,
	dismissedKey,
	dismissedVersion,
	dismissVersion,
	type ServerUpdate
} from './server-update.ts';

// The server update banner's rules (spec 25 §6.2).

const available: ServerUpdate = {
	status: 'available',
	currentVersion: '0.1.0',
	latestVersion: '0.2.0',
	releaseUrl: 'https://github.com/nor0x/otomo/releases/tag/v0.2.0',
	publishedAt: null,
	checkedAt: '2026-12-18T12:00:00Z',
	deployment: 'container',
	releaseNotes: null
};

describe('server update banner', () => {
	it('shows an available update until that version is put off', () => {
		expect(bannerShown(available, null)).toBe(true);
		expect(bannerShown(available, '0.2.0')).toBe(false);
		expect(bannerShown({ ...available, latestVersion: '0.3.0' }, '0.2.0')).toBe(true);
	});

	it('shows nothing without an update', () => {
		expect(bannerShown(undefined, null)).toBe(false);
		expect(bannerShown({ ...available, status: 'upToDate' }, null)).toBe(false);
		expect(bannerShown({ ...available, status: 'failed' }, null)).toBe(false);
	});

	it('remembers the version put off, and survives a storage that refuses', () => {
		const store = new Map<string, string>();
		const storage = {
			getItem: (k: string) => store.get(k) ?? null,
			setItem: (k: string, v: string) => void store.set(k, v)
		};
		dismissVersion('0.2.0', storage);
		expect(store.get(dismissedKey)).toBe('0.2.0');
		expect(dismissedVersion(storage)).toBe('0.2.0');

		const broken = {
			getItem: () => {
				throw new Error('denied');
			},
			setItem: () => {
				throw new Error('denied');
			}
		};
		expect(dismissedVersion(broken)).toBeNull();
		expect(() => dismissVersion('0.2.0', broken)).not.toThrow();
	});
});

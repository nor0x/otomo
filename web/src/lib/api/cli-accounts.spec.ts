import { describe, expect, it } from 'vitest';
import { changelogUrl, versionNotice } from './cli-accounts.ts';

describe('versionNotice', () => {
	const account = {
		auth: 'Subscription' as const,
		updateAvailable: false,
		compatibility: 'Tested' as const
	};

	it('says nothing for a tested, current version', () => {
		expect(versionNotice(account)).toBeNull();
	});

	it('offers an update when npm has a newer release', () => {
		expect(versionNotice({ ...account, updateAvailable: true })).toBe('updateAvailable');
	});

	it('warns about a version newer than the adapter was tested with', () => {
		expect(versionNotice({ ...account, compatibility: 'NewerThanTested' })).toBe('newerThanTested');
	});

	it('puts a version older than supported before an available update', () => {
		expect(
			versionNotice({ ...account, compatibility: 'OlderThanSupported', updateAvailable: true })
		).toBe('olderThanSupported');
	});

	it('has nothing to say for API-key accounts, which install no CLI of their own', () => {
		expect(versionNotice({ ...account, auth: 'ApiKey', updateAvailable: true })).toBeNull();
	});
});

describe('changelogUrl', () => {
	it('links each vendor’s release notes', () => {
		expect(changelogUrl('ClaudeCode')).toContain('anthropics/claude-code');
		expect(changelogUrl('Codex')).toContain('openai/codex');
	});
});

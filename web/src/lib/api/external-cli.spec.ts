import { describe, expect, it } from 'vitest';
import {
	agentVersionNotice,
	cliState,
	externalModelLabel,
	needsSignIn,
	type ExternalCliStatus
} from './external-cli.ts';

const base: ExternalCliStatus = {
	cli: 'ClaudeCode',
	auth: 'Subscription',
	checked: true,
	installed: true,
	version: '2.1.346',
	versionSource: 'Agent',
	pinnedVersion: null,
	pinInstalled: true,
	pinUpdate: null,
	latestVersion: '2.1.360',
	testedVersion: '2.1.346',
	compatibility: 'Tested',
	updateAvailable: true,
	signedIn: true,
	ready: true,
	checkedAt: '2026-12-14T10:00:00Z',
	installCommand: 'npm install -g @anthropic-ai/claude-code@latest',
	loginCommand: 'claude auth login',
	termsAcknowledgedAt: null
};

describe('cliState', () => {
	it('is unchecked until a check ran', () => {
		expect(cliState(undefined)).toBe('unchecked');
		expect(cliState({ ...base, checked: false })).toBe('unchecked');
	});

	it('asks for the install before the sign-in', () => {
		expect(cliState({ ...base, installed: false, signedIn: false, ready: false })).toBe(
			'notInstalled'
		);
		expect(cliState({ ...base, signedIn: false, ready: false })).toBe('notSignedIn');
		expect(cliState(base)).toBe('ready');
	});
});

describe('needsSignIn', () => {
	it('only for subscription logins', () => {
		expect(needsSignIn({ ...base, signedIn: false, ready: false })).toBe(true);
		expect(needsSignIn({ ...base, auth: 'ApiKey', signedIn: false, ready: false })).toBe(false);
		expect(needsSignIn(base)).toBe(false);
	});
});

describe('externalModelLabel', () => {
	it('names the CLI and its model like usage does', () => {
		expect(externalModelLabel({ cli: 'ClaudeCode', model: 'sonnet' })).toBe('claude-code:sonnet');
		expect(externalModelLabel({ cli: 'Codex', model: null })).toBe('codex:default');
	});
});

describe('agentVersionNotice', () => {
	it('says nothing before a check or for a tested version', () => {
		expect(agentVersionNotice(undefined)).toBeNull();
		expect(
			agentVersionNotice({ ...base, checked: false, pinnedVersion: '2.1.300', pinInstalled: false })
		).toBeNull();
		expect(agentVersionNotice(base)).toBeNull();
	});

	it('names a pinned version that is not installed first', () => {
		expect(
			agentVersionNotice({
				...base,
				pinnedVersion: '2.1.360',
				pinInstalled: false,
				compatibility: 'NewerThanTested'
			})
		).toBe('pinNotInstalled');
	});

	it('flags versions outside the tested range', () => {
		expect(agentVersionNotice({ ...base, compatibility: 'NewerThanTested' })).toBe(
			'newerThanTested'
		);
		expect(agentVersionNotice({ ...base, compatibility: 'OlderThanSupported' })).toBe(
			'olderThanSupported'
		);
		expect(agentVersionNotice({ ...base, installed: false, compatibility: 'Unknown' })).toBeNull();
	});
});

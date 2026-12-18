import { describe, expect, it } from 'vitest';
import {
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

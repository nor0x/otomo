import { describe, expect, it } from 'vitest';
import { guardRedirect, isRemoteProfile, safeNext } from './session-guard.ts';

const setUp = { needsSetup: false };
const me = { userId: 'u' };

describe('guardRedirect', () => {
	it('sends everything to setup until the owner exists', () => {
		expect(guardRedirect('/', '', { needsSetup: true }, null)).toBe('/setup');
		expect(guardRedirect('/login', '', { needsSetup: true }, null)).toBe('/setup');
		expect(guardRedirect('/setup', '', { needsSetup: true }, null)).toBeNull();
	});

	it('sends signed-out users to login and remembers where they were going', () => {
		expect(guardRedirect('/', '', setUp, null)).toBe('/login');
		expect(guardRedirect('/agents/x', '?tab=1', setUp, null)).toBe(
			'/login?next=%2Fagents%2Fx%3Ftab%3D1'
		);
		expect(guardRedirect('/login', '', setUp, null)).toBeNull();
		expect(guardRedirect('/setup', '', setUp, null)).toBe('/login');
	});

	it('sends a native app whose token was refused to /connect, never to login', () => {
		expect(guardRedirect('/', '', setUp, null, true)).toBe('/connect?reason=unauthorized');
		expect(guardRedirect('/login', '', setUp, null, true)).toBe('/connect?reason=unauthorized');
		expect(guardRedirect('/agents/x', '', setUp, null, true)).toBe('/connect?reason=unauthorized');
		expect(guardRedirect('/connect', '?reason=unauthorized', setUp, null, true)).toBeNull();
		expect(guardRedirect('/agents', '', setUp, me, true)).toBeNull();
		expect(guardRedirect('/', '', { needsSetup: true }, null, true)).toBe('/setup');
	});

	it('sends a native app on a reset remote server to /connect, not to setup (D58)', () => {
		const reset = { needsSetup: true };
		expect(guardRedirect('/', '', reset, null, true, true)).toBe('/connect?reason=unauthorized');
		expect(guardRedirect('/setup', '', reset, null, true, true)).toBe(
			'/connect?reason=unauthorized'
		);
		expect(guardRedirect('/agents/x', '?tab=1', reset, null, true, true)).toBe(
			'/connect?reason=unauthorized'
		);
		expect(guardRedirect('/connect', '?reason=unauthorized', reset, null, true, true)).toBeNull();
		expect(guardRedirect('/connect', '', reset, null, true, true)).toBeNull();
		// The desktop's own embedded server and the browser still go to setup.
		expect(guardRedirect('/', '', reset, null, true, false)).toBe('/setup');
		expect(guardRedirect('/', '', reset, null, false, true)).toBe('/setup');
		expect(guardRedirect('/setup', '', reset, null, true, false)).toBeNull();
	});

	it('tells remote profiles from the embedded one', () => {
		expect(isRemoteProfile('0193f2a0-0000-7000-8000-000000000001')).toBe(true);
		expect(isRemoteProfile('local')).toBe(false);
		expect(isRemoteProfile(null)).toBe(false);
	});

	it('sends signed-in users away from login and setup', () => {
		expect(guardRedirect('/login', '?next=%2Fjobs', setUp, me)).toBe('/jobs');
		expect(guardRedirect('/setup', '', setUp, me)).toBe('/');
		expect(guardRedirect('/agents', '', setUp, me)).toBeNull();
	});

	it('sends every route to /incompatible while the app and the server do not fit (spec 25 §6.4)', () => {
		const needsSetup = { needsSetup: true };
		expect(guardRedirect('/agents', '', setUp, null, false, false, 'appTooOld')).toBe(
			'/incompatible'
		);
		expect(guardRedirect('/setup', '', needsSetup, null, false, false, 'serverTooOld')).toBe(
			'/incompatible'
		);
		expect(guardRedirect('/login', '', setUp, null, false, false, 'appTooOld')).toBe(
			'/incompatible'
		);
		expect(guardRedirect('/incompatible', '', setUp, null, false, false, 'appTooOld')).toBeNull();
		// Only a native app can switch servers.
		expect(guardRedirect('/connect', '', setUp, null, true, true, 'serverTooOld')).toBeNull();
		expect(guardRedirect('/connect', '', setUp, null, false, false, 'serverTooOld')).toBe(
			'/incompatible'
		);
	});

	it('leaves /incompatible once they fit again', () => {
		expect(guardRedirect('/incompatible', '', setUp, me)).toBe('/');
	});
});

describe('safeNext', () => {
	it('rejects other hosts', () => {
		expect(safeNext('//evil.example')).toBe('/');
		expect(safeNext('https://evil.example')).toBe('/');
		expect(safeNext('/\\evil.example')).toBe('/');
		expect(safeNext(null)).toBe('/');
		expect(safeNext('/agents')).toBe('/agents');
	});
});

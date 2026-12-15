import { describe, expect, it } from 'vitest';
import { guardRedirect, safeNext } from './session-guard.ts';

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

	it('sends signed-in users away from login and setup', () => {
		expect(guardRedirect('/login', '?next=%2Fjobs', setUp, me)).toBe('/jobs');
		expect(guardRedirect('/setup', '', setUp, me)).toBe('/');
		expect(guardRedirect('/agents', '', setUp, me)).toBeNull();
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

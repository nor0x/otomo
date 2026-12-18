import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { CLIENT_API_VERSION, MIN_SERVER_API_VERSION, compatibility } from './compat.ts';

// API compatibility (spec 25 §6.4, D69).

describe('compatibility', () => {
	it('fits while both sides accept the other', () => {
		expect(compatibility({ apiVersion: 3, minClientApiVersion: 2 }, 2, 1)).toBe('ok');
		expect(compatibility({ apiVersion: 3, minClientApiVersion: 3 }, 3, 3)).toBe('ok');
	});

	it('tells an app that is too old from a server that is too old', () => {
		expect(compatibility({ apiVersion: 4, minClientApiVersion: 3 }, 2, 1)).toBe('appTooOld');
		expect(compatibility({ apiVersion: 1, minClientApiVersion: 1 }, 2, 2)).toBe('serverTooOld');
	});

	it('fits the server of the same commit', () => {
		expect(compatibility(serverVersions())).toBe('ok');
	});
});

describe('version rules', () => {
	it('keeps the client API version equal to the server API version of the same commit', () => {
		const { apiVersion, minClientApiVersion } = serverVersions();
		expect(CLIENT_API_VERSION).toBe(apiVersion);
		expect(minClientApiVersion).toBeLessThanOrEqual(apiVersion);
		expect(MIN_SERVER_API_VERSION).toBeLessThanOrEqual(apiVersion);
	});
});

/** `ApiVersion` and `MinClientApiVersion` from the server's MetaEndpoints.cs. */
function serverVersions(): { apiVersion: number; minClientApiVersion: number } {
	const source = readFileSync(
		fileURLToPath(
			new URL('../../../../src/Otomo.Server/Endpoints/MetaEndpoints.cs', import.meta.url)
		),
		'utf8'
	);
	const read = (name: string) => {
		const match = new RegExp(`const int ${name} = (\\d+);`).exec(source);
		if (!match) throw new Error(`${name} not found in MetaEndpoints.cs`);
		return Number(match[1]);
	};
	return { apiVersion: read('ApiVersion'), minClientApiVersion: read('MinClientApiVersion') };
}

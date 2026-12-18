import { describe, expect, it } from 'vitest';
import {
	allowedCommands,
	baseName,
	envRecord,
	envRows,
	formatBytes,
	joinPath,
	nextSessionName,
	parentPath,
	previewKind,
	previewUrl,
	sessionNamePattern,
	statusTone,
	terminalUrl
} from './sandboxes.ts';

const browser = { baseUrl: '', token: null, client: 'web' };
const native = { baseUrl: 'https://otomo.example:8443', token: 'tok en', client: 'desktop' };

describe('terminalUrl', () => {
	it('uses the page origin and the cookie in a browser', () => {
		expect(
			terminalUrl('s1', 'main', { cols: 80, rows: 24 }, browser, {
				protocol: 'http:',
				host: 'localhost:5173'
			})
		).toBe('ws://localhost:5173/ws/sandboxes/s1/terminal?session=main&cols=80&rows=24');
	});

	it('uses wss and passes the token as access_token for native apps', () => {
		const url = new URL(terminalUrl('s1', 'shell-2', { cols: 100, rows: 30 }, native));
		expect(url.protocol).toBe('wss:');
		expect(url.host).toBe('otomo.example:8443');
		expect(url.pathname).toBe('/ws/sandboxes/s1/terminal');
		expect(url.searchParams.get('session')).toBe('shell-2');
		expect(url.searchParams.get('access_token')).toBe('tok en');
	});
});

describe('previewUrl', () => {
	it('prefixes the server for native apps', () => {
		const port = { port: 3000, process: 'node', previewPath: '/api/sandboxes/s1/ports/3000/' };
		expect(previewUrl(port, browser)).toBe('/api/sandboxes/s1/ports/3000/');
		expect(previewUrl(port, native)).toBe(
			'https://otomo.example:8443/api/sandboxes/s1/ports/3000/'
		);
	});
});

describe('paths', () => {
	it('walks up and joins', () => {
		expect(parentPath('/home/agent/workspace')).toBe('/home/agent');
		expect(parentPath('/home/')).toBe('/');
		expect(parentPath('/')).toBeNull();
		expect(joinPath('/home/agent/', '/a.txt')).toBe('/home/agent/a.txt');
		expect(baseName('/home/agent/workspace/site/index.html')).toBe('index.html');
		expect(baseName('/home/agent/')).toBe('agent');
	});
});

describe('previewKind', () => {
	it('previews text and images, never renders SVG or HTML', () => {
		expect(previewKind('photo.PNG')).toBe('image');
		expect(previewKind('logo.svg')).toBe('text');
		expect(previewKind('index.html')).toBe('text');
		expect(previewKind('Makefile')).toBe('text');
		expect(previewKind('archive.zip')).toBe('none');
	});
});

describe('formatting and states', () => {
	it('formats bytes', () => {
		expect(formatBytes(null)).toBe('–');
		expect(formatBytes(512)).toBe('512 B');
		expect(formatBytes(1536)).toBe('1.5 KB');
		expect(formatBytes(20 * 1024 * 1024)).toBe('20 MB');
	});

	it('maps statuses to tones and commands', () => {
		expect(statusTone('Running')).toBe('ok');
		expect(statusTone('Provisioning')).toBe('busy');
		expect(statusTone('Failed')).toBe('error');
		expect(statusTone(null)).toBe('idle');
		expect(allowedCommands('Running')).toEqual(['stop', 'restart', 'rebuild']);
		expect(allowedCommands('Suspended')).toEqual(['start', 'rebuild']);
		expect(allowedCommands('Provisioning')).toEqual(['stop']);
	});
});

describe('terminal sessions', () => {
	it('picks the next free name the server accepts', () => {
		const name = nextSessionName(['main', 'shell-2']);
		expect(name).toBe('shell-3');
		expect(sessionNamePattern.test(name)).toBe(true);
	});
});

describe('env rows', () => {
	it('round-trips and drops blank names', () => {
		const rows = envRows({ A: '1', B: '2' });
		expect(rows).toEqual([
			{ name: 'A', value: '1' },
			{ name: 'B', value: '2' }
		]);
		expect(envRecord([...rows, { name: '  ', value: 'x' }, { name: ' C ', value: '3' }])).toEqual({
			A: '1',
			B: '2',
			C: '3'
		});
	});
});

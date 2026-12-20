import { describe, expect, it } from 'vitest';
import { artifactDataUrl, dataPath, imageUrl, type OpenUiHost } from './host.ts';

const message: OpenUiHost = { surface: 'message', pressed: null };
const artifact: OpenUiHost = {
	surface: 'artifact',
	artifact: { artifactId: '01900000-0000-7000-8000-000000000001', version: 3 },
	pressed: null
};

describe('OpenUI host paths', () => {
	it('accepts only clean data/ paths', () => {
		expect(dataPath('data/sales.csv')).toBe('data/sales.csv');
		expect(dataPath('./data/a/b.json')).toBe('data/a/b.json');
		for (const path of ['index.oui', '/data/x', 'data/../secret', 'data//x', 'data\\x', 'data/./x'])
			expect(dataPath(path)).toBeNull();
	});

	it('resolves data files only in artifacts', () => {
		expect(artifactDataUrl(message, 'data/a.csv')).toBeNull();
		expect(artifactDataUrl(artifact, 'data/a.csv')).toContain('/versions/3/files/data/a.csv');
	});

	it('loads images only from otomo, data: images and artifact data', () => {
		expect(imageUrl(message, 'data:image/png;base64,AAAA')).toBe('data:image/png;base64,AAAA');
		expect(imageUrl(message, '/api/files/01900000-0000-7000-8000-000000000001')).toContain(
			'/api/files/'
		);
		expect(imageUrl(artifact, 'data/chart.png')).toContain('/files/data/chart.png');
		for (const src of [
			'https://tracker.example/p.gif',
			'//tracker.example/p.gif',
			'javascript:alert(1)',
			'data:text/html;base64,AAAA',
			'/api/../admin',
			'/settings'
		])
			expect(imageUrl(artifact, src)).toBeNull();
		expect(imageUrl(message, 'data/chart.png')).toBeNull();
	});
});

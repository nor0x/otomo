import { describe, expect, it } from 'vitest';
import { chartLink, chartLoader, chartResource } from './chart.ts';

const id = '0190aaaa-0000-7000-8000-000000000001';

describe('chart loader', () => {
	it('reads only files of the same version', () => {
		expect(chartResource(id, 2, 'charts/sales.vl.json', 'data/q1.csv')).toBe(
			`/api/artifacts/${id}/versions/2/files/charts/data/q1.csv`
		);
		for (const ref of [
			'https://evil.example/d.csv',
			'//evil.example/d.csv',
			'/api/me',
			'../../x'
		]) {
			expect(chartResource(id, 2, 'charts/sales.vl.json', ref), ref).toBeNull();
		}
	});

	it('allows only http(s) links', () => {
		expect(chartLink('https://example.com/a')).toBe('https://example.com/a');
		expect(chartLink('javascript:alert(1)')).toBeNull();
		expect(chartLink('data:text/html,x')).toBeNull();
		expect(chartLink('relative/path')).toBeNull();
	});

	it('refuses blocked URLs before fetching', async () => {
		const loader = chartLoader(id, 1, 'chart.vl.json');
		await expect(loader.load('https://evil.example/x.json')).rejects.toThrow('Blocked');
		await expect(loader.sanitize('javascript:alert(1)', { context: 'href' })).rejects.toThrow(
			'Blocked'
		);
		await expect(
			loader.sanitize('https://example.com', { context: 'href' })
		).resolves.toMatchObject({
			href: 'https://example.com/',
			rel: 'noopener noreferrer'
		});
	});
});

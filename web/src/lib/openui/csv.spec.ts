import { describe, expect, it } from 'vitest';
import { parseCsv } from './csv.ts';

describe('parseCsv', () => {
	it('keys rows by the header and types numbers', () => {
		expect(parseCsv('region,sales\nNorth,12\r\nSouth,7.5\n')).toEqual({
			rows: [
				{ region: 'North', sales: 12 },
				{ region: 'South', sales: 7.5 }
			]
		});
	});

	it('reads quoted fields with commas, quotes and line breaks', () => {
		expect(parseCsv('a,b\n"x, y","say ""hi""\nthere"\n')).toEqual({
			rows: [{ a: 'x, y', b: 'say "hi"\nthere' }]
		});
	});

	it('keeps blanks as text and skips empty lines', () => {
		expect(parseCsv('a,b\n1,\n\n')).toEqual({ rows: [{ a: 1, b: '' }] });
		expect(parseCsv('')).toEqual({ rows: [] });
	});
});

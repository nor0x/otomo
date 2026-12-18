import { describe, expect, it } from 'vitest';
import {
	needsArtifactDelivery,
	parseMimeTypes,
	schemaProblem,
	supportsJsonSchema
} from './output-types.ts';

describe('output type helpers', () => {
	it('knows which kinds are files and which take a schema', () => {
		expect(needsArtifactDelivery('Docx')).toBe(true);
		expect(needsArtifactDelivery('Html')).toBe(true);
		expect(needsArtifactDelivery('Json')).toBe(false);
		expect(supportsJsonSchema('Json')).toBe(true);
		expect(supportsJsonSchema('Chart')).toBe(true);
		expect(supportsJsonSchema('Markdown')).toBe(false);
	});

	it('checks a schema text before saving', () => {
		expect(schemaProblem('')).toBeNull();
		expect(schemaProblem('{ "type": "object" }')).toBeNull();
		expect(schemaProblem('true')).toBeNull();
		expect(schemaProblem('[1, 2]')).toBe('not_an_object');
		expect(schemaProblem('"text"')).toBe('not_an_object');
		expect(schemaProblem('{ nope')).toMatch(/JSON/);
	});

	it('splits MIME types', () => {
		expect(parseMimeTypes('image/png, application/pdf\nimage/*')).toEqual([
			'image/png',
			'application/pdf',
			'image/*'
		]);
		expect(parseMimeTypes('  ')).toEqual([]);
	});
});

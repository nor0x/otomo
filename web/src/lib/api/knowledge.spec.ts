import { describe, expect, it } from 'vitest';
import {
	formatSize,
	highlight,
	hitSource,
	isIngesting,
	knowledgeTopic,
	parseEntityTypes,
	type KnowledgeHit
} from './knowledge.ts';

describe('knowledge helpers', () => {
	it('highlights query words of three or more letters, case-insensitively', () => {
		expect(highlight('The Keeper keeps the light.', 'who is the keeper')).toEqual([
			{ text: 'The', match: true },
			{ text: ' ', match: false },
			{ text: 'Keeper', match: true },
			{ text: ' keeps ', match: false },
			{ text: 'the', match: true },
			{ text: ' light.', match: false }
		]);
		expect(highlight('a (b) c', 'a.*')).toEqual([{ text: 'a (b) c', match: false }]);
	});

	it('parses entity types: trimmed, deduplicated, comma or newline separated', () => {
		expect(parseEntityTypes('Person, person ,Place\nTool,, ')).toEqual(['Person', 'Place', 'Tool']);
	});

	it('formats sizes, sources, topics and statuses', () => {
		expect(formatSize(null)).toBe('—');
		expect(formatSize(512)).toBe('512 B');
		expect(formatSize(2048)).toBe('2 KB');
		expect(formatSize(3.5 * 1024 * 1024)).toBe('3.5 MB');
		const hit = {
			knowledgeBaseName: 'Staff',
			documentTitle: 'Handbook',
			page: 2,
			headings: ['Duties', 'Night']
		} as KnowledgeHit;
		expect(hitSource(hit)).toBe('Handbook, p. 2 > Duties > Night');
		expect(hitSource(hit, true)).toBe('Staff / Handbook, p. 2 > Duties > Night');
		expect(knowledgeTopic('k1')).toBe('knowledge:k1');
		expect(isIngesting('Embedding')).toBe(true);
		expect(isIngesting('Ready')).toBe(false);
		expect(isIngesting('Failed')).toBe(false);
	});
});

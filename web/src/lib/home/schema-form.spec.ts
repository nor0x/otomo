import { describe, expect, it } from 'vitest';
import { fieldsOf, fieldText, fieldValue } from './schema-form.ts';

const schema = {
	type: 'object',
	properties: {
		groups: { type: 'array', uniqueItems: true, items: { enum: ['needsYou', 'working'] } },
		composer: { type: 'boolean', default: true },
		avatarSize: { type: 'integer', minimum: 24, maximum: 128 },
		agent: { $ref: '#/$defs/agentRef', description: 'Which agent' },
		mode: { enum: ['live', 'snapshot'] },
		tags: { type: 'array', items: { type: 'string' } },
		filter: { type: 'object' }
	},
	$defs: { agentRef: { type: 'string', maxLength: 64 } }
};

describe('block settings fields', () => {
	it('maps option schemas to controls, following $defs references', () => {
		const fields = fieldsOf(schema);
		expect(fields.map((f) => [f.name, f.kind])).toEqual([
			['groups', 'multi'],
			['composer', 'boolean'],
			['avatarSize', 'number'],
			['agent', 'text'],
			['mode', 'select'],
			['tags', 'list'],
			['filter', 'json']
		]);
		expect(fields[0].choices).toEqual(['needsYou', 'working']);
		expect(fields[1].default).toBe(true);
		expect(fields[2]).toMatchObject({ label: 'Avatar Size', min: 24, max: 128, integer: true });
		expect(fields[3].description).toBe('Which agent');
	});

	it('reads inputs back into option values', () => {
		const [, , size, agent, , tags, filter] = fieldsOf(schema);
		expect(fieldValue(size, '40.4')).toBe(40);
		expect(fieldValue(size, '')).toBeUndefined();
		expect(fieldValue(agent, ' @otter ')).toBe('@otter');
		expect(fieldValue(tags, 'a, b,,c')).toEqual(['a', 'b', 'c']);
		expect(fieldValue(filter, '{"a":1}')).toEqual({ a: 1 });
		expect(() => fieldValue(filter, '{')).toThrow();
		expect(fieldText(tags, ['a', 'b'])).toBe('a, b');
		expect(fieldText(filter, { a: 1 })).toBe('{\n  "a": 1\n}');
	});
});

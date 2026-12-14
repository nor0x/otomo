import { describe, expect, it } from 'vitest';
import {
	exactCommand,
	findTrigger,
	matchAgents,
	matchCommands,
	replaceRange,
	expandTemplate,
	menuOptions,
	today,
	userCommandOf
} from './composer-menu.ts';

describe('findTrigger', () => {
	it('opens the slash menu only for a command at the start', () => {
		expect(findTrigger('/', 1)).toEqual({ kind: 'slash', query: '', start: 0, end: 1 });
		expect(findTrigger('/St', 3)).toEqual({ kind: 'slash', query: 'st', start: 0, end: 3 });
		expect(findTrigger('/stop now', 9)).toBeNull();
		expect(findTrigger('see /stop', 9)).toBeNull();
		expect(findTrigger('a/b', 3)).toBeNull();
	});

	it('opens the agent picker after an @ at a word start', () => {
		expect(findTrigger('@', 1)).toEqual({ kind: 'mention', query: '', start: 0, end: 1 });
		expect(findTrigger('ask @res', 8)).toEqual({ kind: 'mention', query: 'res', start: 4, end: 8 });
		expect(findTrigger('ask @res and', 8)).toEqual({
			kind: 'mention',
			query: 'res',
			start: 4,
			end: 8
		});
		expect(findTrigger('mail@example', 12)).toBeNull();
		expect(findTrigger('ask @res ', 9)).toBeNull();
	});
});

describe('replaceRange', () => {
	it('inserts and places the caret after the insertion', () => {
		expect(replaceRange('ask @re please', 4, 7, '@research ')).toEqual({
			text: 'ask @research  please',
			caret: 14
		});
	});
});

describe('commands', () => {
	it('filters by prefix and recognizes a whole command', () => {
		expect(matchCommands('').length).toBe(8);
		expect(matchCommands('s').map((c) => c.name)).toEqual(['stop', 'settings']);
		expect(exactCommand('/stop')?.name).toBe('stop');
		expect(exactCommand('/Plan  ')?.name).toBe('plan');
		expect(exactCommand('/stop now')).toBeNull();
		expect(exactCommand('/unknown')).toBeNull();
	});
});

describe('matchAgents', () => {
	const agents = [
		{ id: '1', name: 'Research Assistant', slug: 'researcher' },
		{ id: '2', name: 'Code Reviewer', slug: 'code' },
		{ id: '3', name: 'Writer', slug: 'writer' }
	];
	it('matches slugs first, then any word of the name', () => {
		expect(matchAgents(agents, 're').map((a) => a.id)).toEqual(['1', '2']);
		expect(matchAgents(agents, 'w').map((a) => a.id)).toEqual(['3']);
		expect(matchAgents(agents, '').map((a) => a.id)).toEqual(['1', '2', '3']);
	});
});

describe('user commands (spec 20)', () => {
	const summarize = {
		id: '1',
		name: 'summarize',
		description: 'Summarize text',
		promptTemplate: 'Summarize for {{agent.name}} on {{ date }}:\n\n{{input}}'
	};
	const review = {
		id: '2',
		name: 'review',
		description: '',
		promptTemplate: 'Review the last change.'
	};

	it('show in the slash menu after the built-ins', () => {
		const options = menuOptions(
			{ kind: 'slash', query: 's', start: 0, end: 2 },
			[],
			[summarize, review]
		);
		expect(options.map((o) => o.key)).toEqual(['stop', 'settings', 'user:1']);
	});

	it('find the command and the text after it', () => {
		expect(userCommandOf('/summarize the meeting\nnotes', [summarize])).toEqual({
			command: summarize,
			input: 'the meeting\nnotes'
		});
		expect(userCommandOf('/summarize', [summarize])?.input).toBe('');
		expect(userCommandOf('/summarized text', [summarize])).toBeNull();
		expect(userCommandOf('please /summarize', [summarize])).toBeNull();
	});

	it('expand {{input}}, {{date}} and {{agent.name}}', () => {
		const values = { input: 'Q3 notes', date: '2026-12-14', agentName: 'Writer' };
		expect(expandTemplate(summarize.promptTemplate, values)).toBe(
			'Summarize for Writer on 2026-12-14:\n\nQ3 notes'
		);
		expect(expandTemplate('Keep {{unknown}} as is: {{input}}', values)).toBe(
			'Keep {{unknown}} as is: Q3 notes'
		);
		expect(expandTemplate(review.promptTemplate, values)).toBe(
			'Review the last change.\n\nQ3 notes'
		);
		expect(expandTemplate(review.promptTemplate, { ...values, input: '' })).toBe(
			'Review the last change.'
		);
		expect(today(new Date(2026, 0, 5))).toBe('2026-01-05');
	});
});

import { describe, expect, it } from 'vitest';
import {
	addressMentions,
	ignoredText,
	parseMentions,
	recipientText,
	type MentionCandidate
} from './mentions.ts';

// Spec 23 §10: the composer's preview follows the server's MentionParser and MentionAddressing.

const slugs = (text: string) => parseMentions(text).map((m) => m.slug);

describe('parseMentions', () => {
	it('finds mentions at the start, after spaces and opening brackets or quotes', () => {
		expect(slugs('@ada hi')).toEqual(['ada']);
		expect(slugs('ask (@bob) and "@cy" or [@dee] {@eve}')).toEqual(['bob', 'cy', 'dee', 'eve']);
		expect(parseMentions('hi @Ada!')).toEqual([{ slug: 'ada', start: 3, length: 4 }]);
	});

	it('ignores e-mail addresses, short or long slugs and words that go on', () => {
		expect(slugs('mail ada@example.com')).toEqual([]);
		expect(slugs('@a and @' + 'x'.repeat(65))).toEqual([]);
		expect(slugs('@ada_bot @adaé')).toEqual([]);
		expect(slugs('@ada, @bob. @cy? @dee-2')).toEqual(['ada', 'bob', 'cy', 'dee-2']);
	});

	it('counts each slug once, case-insensitively', () => {
		expect(slugs('@Ada @ada @ADA @bob')).toEqual(['ada', 'bob']);
	});

	it('skips code spans and fences', () => {
		expect(slugs('run `@ada` and ``x @bob x`` but @cy')).toEqual(['cy']);
		expect(slugs('```\n@ada\n```\n@bob')).toEqual(['bob']);
		expect(slugs('~~~~\n@ada\n~~~\n@bob\n~~~~\n@cy')).toEqual(['cy']);
		expect(slugs('```\n@ada never closed')).toEqual([]);
		expect(slugs('a ` @ada')).toEqual(['ada']); // an unclosed backtick is literal
	});
});

const agent = (slug: string, more: Partial<MentionCandidate> = {}): MentionCandidate => ({
	id: slug,
	slug,
	name: slug.toUpperCase(),
	enabled: true,
	archivedAt: null,
	harnessKind: 'Native',
	...more
});

describe('addressMentions', () => {
	const host = agent('host');
	const agents = [
		host,
		agent('re'),
		agent('wr'),
		agent('off', { enabled: false }),
		agent('old', { archivedAt: '2026-01-01T00:00:00Z' }),
		agent('cli', { harnessKind: 'ExternalCli' }),
		agent('busy'),
		...['g1', 'g2', 'g3', 'g4', 'g5'].map((s) => agent(s))
	];

	it('addresses the host when nobody is mentioned', () => {
		expect(addressMentions('hello', agents, host)).toMatchObject({
			guests: [],
			ignored: [],
			hostAddressed: true,
			mentions: false
		});
	});

	it('addresses guests only, or guests then the host when it is mentioned too', () => {
		const only = addressMentions('@re look', agents, host);
		expect(only.guests.map((a) => a.slug)).toEqual(['re']);
		expect(only.hostAddressed).toBe(false);
		const both = addressMentions('@re @host look', agents, host);
		expect(both.hostAddressed).toBe(true);
		expect(addressMentions('@host only', agents, host)).toMatchObject({
			guests: [],
			hostAddressed: true,
			mentions: true
		});
	});

	it('ignores mentions with the server reasons, in its order', () => {
		const result = addressMentions(
			'@nobody @off @old @cli @busy @re',
			agents,
			host,
			new Set(['busy'])
		);
		expect(result.ignored.map((m) => [m.slug, m.reason])).toEqual([
			['nobody', 'not_found'],
			['off', 'disabled'],
			['old', 'archived'],
			['cli', 'external_cli'],
			['busy', 'guest_busy']
		]);
		expect(result.guests.map((a) => a.slug)).toEqual(['re']);
		// Only ignored mentions: the host answers as if nobody was mentioned.
		expect(addressMentions('@nobody hi', agents, host).hostAddressed).toBe(true);
	});

	it('takes at most five guests', () => {
		const result = addressMentions('@g1 @g2 @g3 @g4 @g5 @re', agents, host);
		expect(result.guests).toHaveLength(5);
		expect(result.ignored).toEqual([{ slug: 're', start: 20, length: 3, reason: 'too_many' }]);
	});

	it('mentions nobody from an agent with an external CLI', () => {
		const cliHost = agent('cli', { harnessKind: 'ExternalCli' });
		expect(addressMentions('@re', agents, cliHost).ignored[0].reason).toBe('external_cli');
	});
});

describe('recipient line', () => {
	it('says who answers and whether the host follows', () => {
		expect(recipientText(['Researcher'], 'Ada', false)).toBe("To: Researcher — Ada won't answer");
		expect(recipientText(['Researcher', 'Writer'], 'Ada', true)).toBe(
			'To: Researcher, Writer, then Ada'
		);
		expect(recipientText([], 'Ada', true)).toBeNull();
	});

	it('explains ignored mentions', () => {
		expect(ignoredText({ slug: 'bob', reason: 'guest_busy' })).toBe(
			'@bob is still answering here.'
		);
		expect(ignoredText({ slug: 'g6', reason: 'too_many' })).toContain('at most 5 agents');
	});
});

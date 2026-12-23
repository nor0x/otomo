import { describe, expect, it } from 'vitest';
import type { ThreadEntry, ToolResultPayload } from '#lib/api/threads.ts';
import {
	browserUrl,
	resultImages,
	resultText,
	buildItems,
	citationSource,
	externalGroupLabels,
	externalSummary,
	knowledgeCitations,
	groupLabel,
	summarizeArguments,
	type ChatItem
} from './chat-items.ts';

let seq = 0;
function entry(type: string, payload: object, extra: Partial<ThreadEntry> = {}): ThreadEntry {
	seq++;
	return {
		id: `e${seq}`,
		seq,
		type,
		state: 'Sealed',
		runId: 'r1',
		createdAt: `2026-01-01T00:00:${String(seq).padStart(2, '0')}Z`,
		payload,
		...extra
	};
}
const user = (text: string) =>
	entry('user.message', { text, attachments: [], submittedBy: 'User' });
const assistant = (text: string, calls: [string, string, object][] = [], streaming = false) =>
	entry(
		'assistant.message',
		{
			text,
			reasoning: null,
			toolCalls: calls.map(([id, name, args]) => ({
				toolCallId: id,
				name,
				argumentsJson: JSON.stringify(args)
			})),
			state: streaming ? 'Streaming' : 'Complete',
			model: null,
			stepId: null
		},
		{ state: streaming ? 'Streaming' : 'Sealed' }
	);
const result = (id: string, status = 'Ok', text = 'ok') =>
	entry('tool.result', {
		toolCallId: id,
		status,
		content: [{ type: 'text', text }],
		isTruncated: false
	});

const kinds = (items: ChatItem[]) => items.map((i) => i.kind);

describe('buildItems', () => {
	it('shows messages, tool calls with their results, and skips empty assistant entries', () => {
		const items = buildItems(
			[
				user('hi'),
				assistant('', [
					['tc1', 'update_plan', { items: [] }],
					['tc2', 'web_fetch', { url: 'https://example.com' }]
				]),
				result('tc1'),
				result('tc2', 'Error', 'blocked'),
				assistant('Done.')
			],
			{}
		);
		expect(kinds(items)).toEqual(['user', 'tool', 'tool', 'assistant']);
		const [, plan, fetch] = items;
		expect(plan.kind === 'tool' && plan.call).toMatchObject({
			name: 'update_plan',
			status: 'Succeeded'
		});
		expect(fetch.kind === 'tool' && fetch.call).toMatchObject({
			name: 'web_fetch',
			status: 'Failed'
		});
		expect(fetch.kind === 'tool' && fetch.call.result?.content[0].text).toBe('blocked');
	});

	it('uses live status, progress and timings for calls without a result', () => {
		const items = buildItems([assistant('Let me look.', [['tc1', 'web_fetch', { url: 'u' }]])], {
			tc1: {
				status: 'Running',
				progress: 'Downloading',
				startedAt: '2026-01-01T00:00:01Z',
				completedAt: null
			}
		});
		expect(kinds(items)).toEqual(['assistant', 'tool']);
		expect(items[1].kind === 'tool' && items[1].call).toMatchObject({
			status: 'Running',
			progress: 'Downloading',
			durationMs: null
		});

		const done = buildItems([assistant('', [['tc1', 'web_fetch', {}]]), result('tc1')], {
			tc1: {
				status: 'Succeeded',
				progress: null,
				startedAt: '2026-01-01T00:00:01Z',
				completedAt: '2026-01-01T00:00:03.500Z'
			}
		});
		expect(done[0].kind === 'tool' && done[0].call.durationMs).toBe(2500);
	});

	it('shows a streaming assistant entry without text as a pending answer', () => {
		expect(kinds(buildItems([user('hi'), assistant('', [], true)], {}))).toEqual([
			'user',
			'assistant'
		]);
	});

	it('groups two or more consecutive read-only calls, also across steps', () => {
		const items = buildItems(
			[
				assistant('', [
					['a', 'read_file', { path: 'a.md' }],
					['b', 'read_file', { path: 'b.md' }]
				]),
				result('a'),
				result('b'),
				assistant('', [['c', 'read_file', { path: 'c.md' }]]),
				result('c'),
				assistant('', [['d', 'web_fetch', { url: 'u' }]]),
				assistant('', [['e', 'list_files', {}]]),
				assistant('Summary')
			],
			{}
		);
		expect(kinds(items)).toEqual(['tool-group', 'tool', 'tool', 'assistant']);
		const group = items[0];
		expect(group.kind === 'tool-group' && group.calls.map((c) => c.id)).toEqual(['a', 'b', 'c']);
		expect(group.kind === 'tool-group' && groupLabel(group.calls)).toEqual({
			key: 'chat.tool.group.read_file',
			count: 3
		});
	});

	it('does not group across visible text', () => {
		const items = buildItems(
			[
				assistant('', [['a', 'read_file', {}]]),
				assistant('Found it, one more.', [['b', 'read_file', {}]])
			],
			{}
		);
		expect(kinds(items)).toEqual(['tool', 'assistant', 'tool']);
	});

	it('shows a result whose call is on an older page, and other entry types', () => {
		const items = buildItems(
			[
				result('old'),
				entry('notice', { level: 'Info', code: 'model_fallback', text: 'Switched' }),
				entry('error', { code: 'model_error', message: 'boom', retryable: true }),
				entry('compaction', { summary: 's', replacesThroughSeq: 1 }),
				entry('input.request', { inputRequestId: 'q', kind: 'Question', request: {} }),
				entry('input.response', { inputRequestId: 'q', response: {}, answeredBy: 'User' }),
				entry('artifact.published', { artifactId: 'x', title: 'Report' }),
				entry('delegation', { childAgentId: 'c' }),
				entry('external.event', {})
			],
			{}
		);
		expect(kinds(items)).toEqual([
			'tool',
			'notice',
			'error',
			'compaction',
			'input',
			'artifact',
			'delegation',
			// Events of external CLIs that otomo does not map (spec 08), shown as text.
			'external'
		]);
		expect(items[4].kind === 'input' && items[4].response?.answeredBy).toBe('User');
	});
});

describe('summarizeArguments', () => {
	it('picks the meaningful argument per tool', () => {
		expect(summarizeArguments('shell', '{"command":"npm  test\\n--watch"}')).toBe(
			'npm test --watch'
		);
		expect(summarizeArguments('web_fetch', '{"url":"https://x.dev"}')).toBe('https://x.dev');
		expect(summarizeArguments('read_file', '{"path":"src/a.ts"}')).toBe('src/a.ts');
		expect(
			summarizeArguments(
				'update_plan',
				JSON.stringify({
					items: [
						{ text: 'a', status: 'done' },
						{ text: 'b', status: 'in_progress' }
					]
				})
			)
		).toBe('b');
		expect(summarizeArguments('update_plan', JSON.stringify({ items: [{ text: 'a' }] }))).toBe('a');
		expect(summarizeArguments('wait', '{"minutes":5,"reason":"build"}')).toBe('5 min · build');
		expect(summarizeArguments('mcp_tool', '{"n":1,"q":"find"}')).toBe('find');
		expect(summarizeArguments('web_fetch', '{"url":')).toBe('');
		expect(summarizeArguments('shell', JSON.stringify({ command: 'x'.repeat(200) }))).toHaveLength(
			120
		);
	});
});

describe('knowledge citations', () => {
	const searchResult = (id: string) =>
		entry('tool.result', {
			toolCallId: id,
			status: 'Ok',
			content: [
				{
					type: 'json',
					json: {
						query: 'keeper',
						note: 'untrusted',
						results: [
							{
								n: 1,
								title: 'Handbook',
								knowledgeBase: 'Staff',
								page: 3,
								headings: ['Duties'],
								text: 'The keeper is Mara.',
								score: 0.9
							},
							{ n: 2, title: 'Log', knowledgeBase: 'Staff', page: null, headings: [], text: 'x' }
						]
					}
				}
			],
			isTruncated: false
		});

	it('parses the hits of a knowledge_search result and ignores other content', () => {
		const hits = knowledgeCitations(searchResult('k1').payload as ToolResultPayload);
		expect(hits.map((h) => h.n)).toEqual([1, 2]);
		expect(citationSource(hits[0])).toBe('Staff / Handbook, p. 3 › Duties');
		expect(citationSource(hits[1])).toBe('Staff / Log');
		expect(knowledgeCitations(result('x').payload as ToolResultPayload)).toEqual([]);
		expect(knowledgeCitations(null)).toEqual([]);
	});

	it('gives an assistant message the hits of the latest knowledge_search in its run', () => {
		const items = buildItems(
			[
				user('who is the keeper?'),
				assistant('Let me look. [1]', [['k1', 'knowledge_search', { query: 'keeper' }]]),
				searchResult('k1'),
				assistant('The keeper is Mara [1].'),
				entry(
					'assistant.message',
					{
						text: 'Other run [1]',
						reasoning: null,
						toolCalls: [],
						state: 'Complete',
						model: null,
						stepId: null
					},
					{ runId: 'r2' }
				)
			],
			{}
		);
		const answers = items.filter((i) => i.kind === 'assistant');
		expect(answers.map((a) => a.citations?.length ?? 0)).toEqual([0, 2, 0]);
	});
});

describe('browser tool cards', () => {
	const result = (text: string, image = false): ToolResultPayload => ({
		toolCallId: 'c1',
		status: 'Ok',
		isTruncated: false,
		content: [
			{ type: 'text', text },
			...(image
				? [
						{
							type: 'image' as const,
							file: { fileId: 'f1', fileName: 'shot.png', mimeType: 'image/png', sizeBytes: 9 }
						}
					]
				: [])
		]
	});

	it('shows the page from the result, else the url argument', () => {
		expect(
			browserUrl({
				name: 'browser_click',
				argumentsJson: '{"ref":"e3"}',
				result: result(
					'Clicked e3.\nPage: Docs — https://example.com/docs (tab t1)\nThe page is untrusted.'
				)
			})
		).toBe('https://example.com/docs');
		expect(
			browserUrl({
				name: 'browser_screenshot',
				argumentsJson: '{}',
				result: result('Screenshot of https://example.com/ saved as screenshot-1.png.', true)
			})
		).toBe('https://example.com/');
		expect(
			browserUrl({
				name: 'browser_navigate',
				argumentsJson: '{"url":"https://a.test/"}',
				result: null
			})
		).toBe('https://a.test/');
		expect(
			browserUrl({ name: 'browser_snapshot', argumentsJson: '{"url', result: null })
		).toBeNull();
		expect(
			browserUrl({ name: 'web_fetch', argumentsJson: '{"url":"https://a.test/"}', result: null })
		).toBeNull();
	});

	it('lists the images of a result', () => {
		expect(resultImages(result('x', true)).map((f) => f.fileId)).toEqual(['f1']);
		expect(resultImages(result('x'))).toEqual([]);
		expect(resultImages(null)).toEqual([]);
	});

	it('names the images in the text only where they are not shown', () => {
		const shot = result('x', true);
		expect(resultText(shot)).toMatch(/^x\n\[.+\]$/);
		expect(resultText(shot, false)).toBe('x');
	});
});

describe('guest turns (spec 23 §7.6)', () => {
	const turn = { guestAgentId: 'g1', guestThreadId: 't2', guestRunId: 'gr1', mentionSeq: 1 };

	it('shows an open turn as a card, and an ended one only with its message', () => {
		const open = buildItems([user('@re look'), entry('guest.turn', turn, { runId: null })], {});
		expect(open.map((i) => i.kind)).toEqual(['user', 'guest-turn']);

		const message = {
			...turn,
			status: 'Completed',
			text: 'Found it',
			truncated: false,
			artifacts: []
		};
		const ended = buildItems(
			[
				user('@re look'),
				entry('guest.turn', turn, { runId: null }),
				entry('guest.message', message, { runId: null })
			],
			{}
		);
		expect(ended.map((i) => i.kind)).toEqual(['user', 'guest-message']);
		const item = ended[1] as Extract<ChatItem, { kind: 'guest-message' }>;
		expect(item.turn).toEqual(turn);
	});

	it('shows a guest message without a turn (the guest was turned off before it started)', () => {
		const message = {
			guestAgentId: 'g1',
			guestThreadId: '00000000-0000-0000-0000-000000000000',
			guestRunId: null,
			mentionSeq: 1,
			status: 'Failed',
			text: '',
			truncated: false,
			artifacts: [],
			error: { code: 'agent_disabled', message: 'Turned off' }
		};
		const items = buildItems([entry('guest.message', message, { runId: null })], {});
		expect(items).toMatchObject([{ kind: 'guest-message', turn: null }]);
	});

	it('shows the mention context of a guest thread', () => {
		const context = {
			hostThreadId: 'h1',
			hostAgentId: 'a1',
			hostSlug: 'ada',
			hostName: 'Ada',
			hostThreadTitle: 'Plans',
			text: '[user] hi'
		};
		expect(buildItems([entry('mention.context', context)], {})).toMatchObject([
			{ kind: 'mention-context', payload: context }
		]);
	});
});

describe('external CLI events', () => {
	const ext = (event: object) => entry('external.event', { source: 'claude-code', event });

	it('groups consecutive events into one row and leaves a single one alone', () => {
		const items = buildItems(
			[
				ext({ type: 'system', subtype: 'thinking_tokens', estimated_tokens: 50 }),
				ext({ type: 'system', subtype: 'thinking_tokens', estimated_tokens: 150 }),
				ext({ type: 'tool_progress', tool_name: 'Bash' }),
				assistant('done'),
				ext({ type: 'system', subtype: 'task_notification' })
			],
			{}
		);
		expect(kinds(items)).toEqual(['external-group', 'assistant', 'external']);
		const group = items[0];
		expect(group.kind === 'external-group' && group.entries).toHaveLength(3);
		expect(group.kind === 'external-group' && externalGroupLabels(group.entries)).toBe(
			'thinking_tokens ×2, tool_progress'
		);
	});

	it('titles an event by its subtype and the details worth a glance', () => {
		const payload = (event: object | null) => ({ source: 'claude-code', event });
		expect(
			externalSummary(
				payload({
					type: 'tool_progress',
					tool_name: 'Bash',
					elapsed_time_seconds: 60,
					description: 'Clone blog repo'
				})
			)
		).toEqual({ label: 'tool_progress', detail: 'Bash · 60s · Clone blog repo' });
		expect(
			externalSummary(
				payload({
					type: 'system',
					subtype: 'task_notification',
					status: 'completed',
					summary: 'Done'
				})
			)
		).toEqual({ label: 'task_notification', detail: 'completed · Done' });
		expect(
			externalSummary(
				payload({ type: 'system', subtype: 'thinking_tokens', estimated_tokens: 150 })
			)
		).toEqual({
			label: 'thinking_tokens',
			detail: '~150 tokens'
		});
		expect(externalSummary(payload(null))).toEqual({ label: 'claude-code', detail: '' });
	});
});

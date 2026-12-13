import { describe, expect, it } from 'vitest';
import type { ThreadEntry } from '#lib/api/threads.ts';
import {
	buildItems,
	formatDuration,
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
			'delegation'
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

describe('formatDuration', () => {
	it('formats milliseconds, seconds and minutes', () => {
		expect(formatDuration(420)).toBe('420 ms');
		expect(formatDuration(2500)).toBe('2.5 s');
		expect(formatDuration(42_000)).toBe('42 s');
		expect(formatDuration(125_000)).toBe('2 min 5 s');
	});
});

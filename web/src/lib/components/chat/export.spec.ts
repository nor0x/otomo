import { describe, expect, it } from 'vitest';
import type { EntryDto } from '#lib/api/threads.ts';
import { exportFileName, threadToMarkdown } from './export.ts';

let seq = 0;
const entry = (type: string, payload: object): EntryDto => ({
	id: `e${++seq}`,
	seq,
	type,
	state: 'Sealed',
	runId: 'r',
	createdAt: '2026-01-01T00:00:00Z',
	payload
});

const labels = {
	you: 'You',
	exported: 'Exported from otomo',
	tool: 'Tool',
	error: 'Error',
	summary: 'Summary of earlier messages'
};

describe('threadToMarkdown', () => {
	it('writes messages, attachments, tool calls with results, notices and errors', () => {
		const md = threadToMarkdown(
			'Research',
			'Helper',
			[
				entry('user.message', {
					text: 'Find it',
					attachments: [
						{ fileId: 'f', fileName: 'a.pdf', mimeType: 'application/pdf', sizeBytes: 1 }
					],
					submittedBy: 'User'
				}),
				entry('assistant.message', {
					text: 'Looking.',
					reasoning: 'secret thoughts',
					toolCalls: [
						{ toolCallId: 't1', name: 'web_fetch', argumentsJson: '{"url":"https://x.dev"}' }
					],
					state: 'Complete',
					model: null,
					stepId: null
				}),
				entry('tool.result', {
					toolCallId: 't1',
					status: 'Ok',
					content: [{ type: 'text', text: 'has ``` fences' }],
					isTruncated: false
				}),
				entry('notice', { level: 'Info', code: 'x', text: 'Switched model' }),
				entry('error', { code: 'model_error', message: 'Boom', retryable: false })
			],
			labels
		);
		expect(md).toBe(
			[
				'# Research',
				'',
				'_Exported from otomo_',
				'',
				'## You',
				'',
				'Find it',
				'',
				'- 📎 a.pdf',
				'',
				'## Helper',
				'',
				'Looking.',
				'',
				'> **Tool** `web_fetch` https://x.dev → Ok',
				'>',
				'> ````',
				'> has ``` fences',
				'> ````',
				'',
				'_Switched model_',
				'',
				'**Error:** Boom',
				''
			].join('\n')
		);
		expect(md).not.toContain('secret thoughts');
	});
});

describe('exportFileName', () => {
	it('removes characters file systems reject', () => {
		expect(exportFileName('Plan: Q1/Q2 "draft"?')).toBe('Plan Q1 Q2 draft.md');
		expect(exportFileName('  ')).toBe('chat.md');
		expect(exportFileName('a\tb')).toBe('a b.md');
	});
});

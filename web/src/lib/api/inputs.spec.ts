import { describe, expect, it } from 'vitest';
import {
	cleanForm,
	editDiff,
	formDefaults,
	missingRequired,
	summarizeResponse,
	type ApprovalPayload,
	type JsonSchema,
	type QuestionPayload
} from './inputs.ts';

const question: QuestionPayload = {
	kind: 'Question',
	prompt: 'Which regions?',
	options: [
		{ id: 'eu', label: 'Europe' },
		{ id: 'us', label: 'United States' }
	],
	multiSelect: true,
	allowFreeText: true,
	source: 'ask_user'
};

const approval: ApprovalPayload = {
	kind: 'Approval',
	toolName: 'shell',
	toolSource: 'Builtin',
	arguments: { command: 'npm test' },
	approvalKey: 'npm test',
	risk: 'Write',
	reason: 'Policy: ask before write tools.',
	rememberPatterns: ['shell(npm test)']
};

describe('summarizeResponse', () => {
	it('names the chosen options and the text', () => {
		expect(
			summarizeResponse(question, { selectedOptionIds: ['eu', 'us'], text: 'and Asia' }, 'User')
		).toEqual({
			key: 'input.summary.answered',
			values: { answer: 'Europe · United States · and Asia' }
		});
	});

	it('names the clicked control of a question UI', () => {
		expect(
			summarizeResponse(
				question,
				{ ui: { label: 'Send', message: 'Send it', formState: { dest: {} } } },
				'User'
			)
		).toEqual({ key: 'input.summary.answered', values: { answer: 'Send' } });
	});

	it('describes approvals, rejections, timeouts and dismissals', () => {
		expect(summarizeResponse(approval, { decision: 'approve' }, 'User').key).toBe(
			'input.summary.approved'
		);
		expect(
			summarizeResponse(approval, { decision: 'approve', remember: 'thread' }, 'User').key
		).toBe('input.summary.approvedThread');
		expect(summarizeResponse(approval, { decision: 'reject', note: 'no' }, 'User')).toEqual({
			key: 'input.summary.rejectedWithNote',
			values: { note: 'no' }
		});
		expect(summarizeResponse(approval, {}, 'Timeout').key).toBe('input.summary.expired');
		expect(summarizeResponse(question, { timedOut: true }, 'Timeout').key).toBe(
			'input.summary.timedOut'
		);
		expect(summarizeResponse(question, {}, 'Cancelled').key).toBe('input.summary.dismissed');
	});
});

describe('editDiff', () => {
	it('splits old and new text into lines', () => {
		expect(editDiff({ path: 'a.ts', oldText: 'a\nb', newText: 'c' })).toEqual({
			removed: ['a', 'b'],
			added: ['c']
		});
		expect(editDiff({ command: 'ls' })).toBeNull();
	});
});

describe('schema forms', () => {
	const schema: JsonSchema = {
		type: 'object',
		required: ['city'],
		properties: {
			city: { type: 'string' },
			nights: { type: 'integer', default: 2 },
			breakfast: { type: 'boolean' },
			contact: {
				type: 'object',
				required: ['email'],
				properties: { email: { type: 'string', format: 'email' } }
			}
		}
	};

	it('starts from defaults', () => {
		expect(formDefaults(schema)).toEqual({ nights: 2, breakfast: false, contact: {} });
	});

	it('finds empty required fields, also nested', () => {
		expect(missingRequired(schema, { city: '', contact: {} })).toEqual(['city', 'contact.email']);
		expect(missingRequired(schema, { city: 'Graz', contact: { email: 'a@b.c' } })).toEqual([]);
	});

	it('drops empty values', () => {
		expect(cleanForm({ city: 'Graz', nights: null, note: '', contact: { email: '' } })).toEqual({
			city: 'Graz',
			contact: {}
		});
	});
});

import type { ActionEvent } from '@openuidev/svelte-lang';
import { describe, expect, it } from 'vitest';
import { toOpenUiAction } from './actions.ts';

const event = (
	type: string,
	params: Record<string, unknown> = {},
	extra: Partial<ActionEvent> = {}
): ActionEvent => ({
	type,
	params,
	humanFriendlyMessage: '',
	...extra
});

describe('toOpenUiAction', () => {
	it('sends @ToAssistant with the clicked label, form state and context', () => {
		const result = toOpenUiAction(
			event(
				'continue_conversation',
				{ context: { id: 7 } },
				{
					humanFriendlyMessage: 'Break down by region',
					formName: 'f',
					formState: { f: { a: { value: 1 } } }
				}
			),
			'Regions',
			'message'
		);
		expect(result).toEqual({
			action: {
				kind: 'send',
				label: 'Regions',
				message: 'Break down by region',
				formName: 'f',
				formState: { f: { a: { value: 1 } } },
				context: { id: 7 }
			}
		});
	});

	it('uses the label as the message of a plain button and caps the label', () => {
		const long = 'x'.repeat(300);
		const result = toOpenUiAction(
			event('continue_conversation', {}, { formState: {} }),
			long,
			'message'
		);
		expect(result).toMatchObject({ action: { message: long, formState: null } });
		expect('action' in result && result.action.kind === 'send' && result.action.label.length).toBe(
			200
		);
	});

	it('refuses messages and payloads over the limits', () => {
		expect(
			toOpenUiAction(
				event('continue_conversation', {}, { humanFriendlyMessage: 'x'.repeat(4001) }),
				'a',
				'message'
			)
		).toHaveProperty('refused');
		expect(
			toOpenUiAction(
				event('continue_conversation', { context: 'x'.repeat(33_000) }),
				'a',
				'message'
			)
		).toHaveProperty('refused');
	});

	it('opens only https: links', () => {
		expect(
			toOpenUiAction(event('open_url', { url: 'https://example.com' }), null, 'message')
		).toEqual({
			action: { kind: 'openUrl', url: 'https://example.com' }
		});
		for (const url of ['javascript:alert(1)', 'http://example.com', 'data:text/html,x', 'nonsense'])
			expect(toOpenUiAction(event('open_url', { url }), null, 'message')).toHaveProperty('refused');
	});

	it('navigates only to named routes', () => {
		expect(toOpenUiAction(event('Navigate', { route: 'inbox' }), null, 'message')).toEqual({
			action: { kind: 'navigate', route: 'inbox', id: null }
		});
		expect(toOpenUiAction(event('Navigate', { route: '/admin' }), null, 'message')).toHaveProperty(
			'refused'
		);
	});

	it('composes and copies text', () => {
		expect(toOpenUiAction(event('Compose', { text: 'Hi' }), null, 'message')).toEqual({
			action: { kind: 'compose', text: 'Hi' }
		});
		expect(toOpenUiAction(event('Copy', { text: 'abc' }), null, 'message')).toEqual({
			action: { kind: 'copy', text: 'abc' }
		});
		expect(toOpenUiAction(event('Copy', { text: '' }), null, 'message')).toHaveProperty('refused');
	});

	it('downloads only data/ files, and only in artifacts', () => {
		expect(toOpenUiAction(event('Download', { path: 'data/a.csv' }), null, 'artifact')).toEqual({
			action: { kind: 'download', path: 'data/a.csv' }
		});
		expect(
			toOpenUiAction(event('Download', { path: 'data/a.csv' }), null, 'message')
		).toHaveProperty('refused');
		expect(
			toOpenUiAction(event('Download', { path: 'data/../x' }), null, 'artifact')
		).toHaveProperty('refused');
	});

	it('refuses actions it does not know', () => {
		expect(toOpenUiAction(event('DeleteEverything'), null, 'message')).toHaveProperty('refused');
	});
});

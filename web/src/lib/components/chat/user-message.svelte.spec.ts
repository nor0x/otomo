import { describe, expect, it } from 'vitest';
import { render } from 'vitest-browser-svelte';
import type { ThreadEntry } from '#lib/api/threads.ts';
import UserMessage from './user-message.svelte';

const entry = (payload: object) =>
	({
		id: '01900000-0000-7000-8000-000000000001',
		seq: 5,
		type: 'user.message',
		state: 'Sealed',
		payload: { attachments: [], submittedBy: 'User', ...payload }
	}) as unknown as ThreadEntry;

describe('user message with a UI action', () => {
	it('shows what was clicked, the message, and the values on request', async () => {
		const screen = await render(UserMessage, {
			entry: entry({
				text: 'Write the report',
				uiAction: {
					source: { kind: 'Message', entrySeq: 2, blockIndex: 0 },
					action: 'continue_conversation',
					label: 'Send',
					formName: 'report',
					formState: { period: { value: 'q3' } },
					context: { orderId: 42 }
				}
			})
		});
		await expect
			.element(screen.getByTestId('ui-action-title'))
			.toHaveTextContent('Submitted report');
		await expect
			.element(screen.getByTestId('ui-action-text'))
			.toHaveTextContent('Write the report');
		await expect.element(screen.getByTestId('ui-action-details')).not.toBeInTheDocument();
		await screen.getByTestId('ui-action-details-toggle').click();
		await expect.element(screen.getByTestId('ui-action-details')).toBeVisible();
		const details = screen.getByTestId('ui-action-details').element().textContent ?? '';
		expect(details).toContain('"q3"');
		expect(details).toContain('"orderId": 42');
	});

	it('names the clicked control when there is no form', async () => {
		const screen = await render(UserMessage, {
			entry: entry({
				text: 'Go on',
				uiAction: {
					source: { kind: 'Message', entrySeq: 2, blockIndex: 0 },
					action: 'continue_conversation',
					label: 'Break down by region'
				}
			})
		});
		await expect
			.element(screen.getByTestId('ui-action-label'))
			.toHaveTextContent('Break down by region');
		await expect.element(screen.getByTestId('ui-action-details-toggle')).not.toBeInTheDocument();
	});
});

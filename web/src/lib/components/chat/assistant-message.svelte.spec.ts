import { describe, expect, it } from 'vitest';
import { render } from 'vitest-browser-svelte';
import type { AssistantMessagePayload, ThreadEntry } from '#lib/api/threads.ts';
import '../../../routes/layout.css';
import AssistantMessage from './assistant-message.svelte';

const payload = {
	text: `${'word '.repeat(60)}[1]`,
	state: 'Completed'
} as unknown as AssistantMessagePayload;
const entry = {
	id: '01900000-0000-7000-8000-000000000001',
	seq: 5,
	type: 'assistant.message',
	state: 'Sealed',
	payload
} as unknown as ThreadEntry;
const citation = {
	n: 1,
	title: 'Handbook',
	knowledgeBase: 'Docs',
	page: null,
	headings: [],
	text: 'The source.',
	score: 1
};

describe('citation preview', () => {
	// The message list hides what is wider than its column (issue 38), so the preview has to stay inside it.
	it.each([300, 600])('stays inside a message %i px wide', async (width) => {
		const screen = await render(AssistantMessage, { entry, payload, citations: [citation] });
		const container = screen.container;
		container.style.width = `${width}px`;
		const button = container.querySelector<HTMLElement>('[data-cite]')!;
		// Puts the citation at the right edge.
		button.style.cssText = 'display: block; margin-left: auto; width: fit-content';
		button.click();
		await expect.element(screen.getByTestId('citation-preview')).toBeVisible();
		const message = screen.getByTestId('assistant-message').element().getBoundingClientRect();
		const preview = screen.getByTestId('citation-preview').element().getBoundingClientRect();
		expect(preview.left).toBeGreaterThanOrEqual(message.left);
		expect(preview.right).toBeLessThanOrEqual(message.right);
	});
});

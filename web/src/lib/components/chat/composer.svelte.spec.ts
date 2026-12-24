import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { userEvent } from 'vitest/browser';
import { AttachmentQueue } from './attachments.svelte.ts';
import Composer from './composer.svelte';

// The composer clears what it sent, but keeps text the user typed while the message was on its way.

vi.mock('#lib/speech/speech-status.svelte.ts', () => ({
	speechStatus: { ready: false, settings: null, ensure: () => Promise.resolve() }
}));

function pendingSend() {
	let finish: (ok: boolean) => void = () => {};
	const onsend = vi.fn(
		(message: { text: string; mode: string; attachments: string[] }) =>
			new Promise<boolean>((resolve) => {
				void message;
				finish = resolve;
			})
	);
	return { onsend, finish: (ok = true) => finish(ok) };
}

async function setup() {
	const send = pendingSend();
	const screen = await render(Composer, {
		// Nothing is attached in these tests, so nothing is uploaded.
		attachments: new AttachmentQueue(),
		onsend: send.onsend,
		oncommand: () => {}
	});
	const box = screen.getByRole('combobox', { name: 'Message' });
	return { send, box };
}

describe('the composer', () => {
	it('clears the box once the message is sent', async () => {
		const { send, box } = await setup();
		await userEvent.fill(box, 'first');
		await userEvent.keyboard('{Enter}');
		expect(send.onsend).toHaveBeenCalledWith(expect.objectContaining({ text: 'first' }));
		send.finish();
		await expect.element(box).toHaveValue('');
	});

	it('keeps text typed while the message was being sent', async () => {
		const { send, box } = await setup();
		await userEvent.fill(box, 'first');
		await userEvent.keyboard('{Enter}');
		await userEvent.fill(box, 'second');
		send.finish();
		await new Promise((resolve) => setTimeout(resolve, 50));
		await expect.element(box).toHaveValue('second');
	});

	it('keeps the text when sending fails', async () => {
		const { send, box } = await setup();
		await userEvent.fill(box, 'first');
		await userEvent.keyboard('{Enter}');
		send.finish(false);
		await new Promise((resolve) => setTimeout(resolve, 50));
		await expect.element(box).toHaveValue('first');
	});
});

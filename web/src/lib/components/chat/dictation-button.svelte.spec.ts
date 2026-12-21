import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { userEvent } from 'vitest/browser';
import { ApiError } from '#lib/api/errors.ts';
import type { Transcription } from '#lib/api/speech.ts';
import { RecorderFailure, type Recording } from '#lib/speech/recorder.ts';
import DictationButton from './dictation-button.svelte';

// The composer's microphone button (spec 29 §6.6, SP-07) with a fake recorder and transcriber.

const toast = vi.hoisted(() => ({ error: vi.fn(), message: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

function fakeRecorder() {
	const calls = { stopped: 0, cancelled: 0 };
	const recording: Recording = {
		level: () => 0.5,
		stop: () => {
			calls.stopped++;
			return Promise.resolve(new Blob(['wav'], { type: 'audio/wav' }));
		},
		cancel: () => void calls.cancelled++
	};
	return { calls, start: vi.fn(() => Promise.resolve(recording)) };
}

const result = (text: string): Transcription => ({ text, durationMs: 1200, engine: 'local' });

describe('the dictation button', () => {
	it('records on the first click and inserts the transcript after the second', async () => {
		const recorder = fakeRecorder();
		const transcribe = vi.fn(() => Promise.resolve(result('  hello there ')));
		const oninsert = vi.fn();
		const states: string[] = [];
		const screen = await render(DictationButton, {
			support: 'ok',
			start: recorder.start,
			transcribe,
			oninsert,
			onstate: (s: string) => states.push(s)
		});
		const button = screen.getByTestId('dictation-button');
		await expect.element(button).toHaveAttribute('aria-pressed', 'false');
		await expect.element(button).toHaveAccessibleName('Start voice input');

		await button.click();
		await expect.element(button).toHaveAttribute('data-state', 'recording');
		await expect.element(button).toHaveAttribute('aria-pressed', 'true');
		await expect.element(button).toHaveAccessibleName('Stop voice input and transcribe');
		await expect.element(screen.getByTestId('dictation-clock')).toHaveTextContent('0:00');
		await expect.element(screen.getByRole('status')).toHaveTextContent('Recording');

		await button.click();
		await vi.waitFor(() => expect(oninsert).toHaveBeenCalledWith('hello there'));
		expect(recorder.calls.stopped).toBe(1);
		expect(transcribe).toHaveBeenCalledOnce();
		await expect.element(button).toHaveAttribute('data-state', 'idle');
		await expect.element(screen.getByRole('status')).toHaveTextContent('Transcript added');
		expect(states).toEqual(['starting', 'recording', 'transcribing', 'idle']);
	});

	it('discards the recording on Esc without letting the key through', async () => {
		const recorder = fakeRecorder();
		const transcribe = vi.fn(() => Promise.resolve(result('never')));
		const outer = vi.fn();
		window.addEventListener('keydown', outer);
		try {
			const screen = await render(DictationButton, {
				support: 'ok',
				start: recorder.start,
				transcribe,
				oninsert: vi.fn()
			});
			const button = screen.getByTestId('dictation-button');
			await button.click();
			await expect.element(button).toHaveAttribute('data-state', 'recording');
			await userEvent.keyboard('{Escape}');
			await expect.element(button).toHaveAttribute('data-state', 'idle');
			expect(recorder.calls.cancelled).toBe(1);
			expect(transcribe).not.toHaveBeenCalled();
			expect(outer).not.toHaveBeenCalled();
		} finally {
			window.removeEventListener('keydown', outer);
		}
	});

	it('says when nothing was heard', async () => {
		toast.message.mockClear();
		const recorder = fakeRecorder();
		const oninsert = vi.fn();
		const screen = await render(DictationButton, {
			support: 'ok',
			start: recorder.start,
			transcribe: () => Promise.resolve(result('   ')),
			oninsert
		});
		const button = screen.getByTestId('dictation-button');
		await button.click();
		await expect.element(button).toHaveAttribute('data-state', 'recording');
		await button.click();
		await vi.waitFor(() => expect(toast.message).toHaveBeenCalledWith("Didn't catch that"));
		expect(oninsert).not.toHaveBeenCalled();
	});

	it('explains a denied microphone', async () => {
		toast.error.mockClear();
		const screen = await render(DictationButton, {
			support: 'ok',
			start: () => Promise.reject(new RecorderFailure('denied')),
			oninsert: vi.fn()
		});
		const button = screen.getByTestId('dictation-button');
		await button.click();
		await vi.waitFor(() =>
			expect(toast.error).toHaveBeenCalledWith(
				'Allow microphone access for otomo in your browser or system settings'
			)
		);
		await expect.element(button).toHaveAttribute('data-state', 'idle');
	});

	it('shows the server error and reports it', async () => {
		toast.error.mockClear();
		const error = new ApiError({
			status: 409,
			errorCode: 'speech_off',
			title: 'Voice input is off.'
		});
		const onerror = vi.fn();
		const screen = await render(DictationButton, {
			support: 'ok',
			start: fakeRecorder().start,
			transcribe: () => Promise.reject(error),
			oninsert: vi.fn(),
			onerror
		});
		const button = screen.getByTestId('dictation-button');
		await button.click();
		await expect.element(button).toHaveAttribute('data-state', 'recording');
		await button.click();
		await vi.waitFor(() => expect(toast.error).toHaveBeenCalledWith('Voice input is off.'));
		expect(onerror).toHaveBeenCalledWith(error);
	});

	it('is disabled with an explanation when the page cannot record', async () => {
		const screen = await render(DictationButton, { support: 'insecure', oninsert: vi.fn() });
		const button = screen.getByTestId('dictation-button');
		await expect.element(button).toBeDisabled();
		await expect
			.element(button)
			.toHaveAttribute('title', "Voice input needs HTTPS or this computer's address");
	});

	it('stops by itself at the maximum length and transcribes', async () => {
		const recorder = fakeRecorder();
		const oninsert = vi.fn();
		const screen = await render(DictationButton, {
			support: 'ok',
			maxSeconds: 1,
			start: recorder.start,
			transcribe: () => Promise.resolve(result('long talk')),
			oninsert
		});
		await screen.getByTestId('dictation-button').click();
		await vi.waitFor(() => expect(oninsert).toHaveBeenCalledWith('long talk'), { timeout: 3000 });
		expect(recorder.calls.stopped).toBe(1);
	});
});

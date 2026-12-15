import { describe, expect, it, vi } from 'vitest';
import { resumeCheckAfterMs } from './hub.svelte.ts';
import { followResume } from './resume.ts';

function setup(initial: DocumentVisibilityState = 'visible') {
	const doc = Object.assign(new EventTarget(), { visibilityState: initial });
	const win = new EventTarget();
	let native: ((info: { backgroundMs: number }) => void) | undefined;
	const offNative = vi.fn();
	const bridge = {
		onResume: (handler: (info: { backgroundMs: number }) => void) => {
			native = handler;
			return offNative;
		}
	};
	let now = 1_000_000;
	const hub = { resume: vi.fn(() => Promise.resolve()), setVisible: vi.fn() };
	const stop = followResume(hub, {
		document: doc,
		window: win,
		bridge,
		now: () => now
	});
	return {
		hub,
		stop,
		offNative,
		advance: (ms: number) => (now += ms),
		show: (state: DocumentVisibilityState) => {
			doc.visibilityState = state;
			doc.dispatchEvent(new Event('visibilitychange'));
		},
		online: () => win.dispatchEvent(new Event('online')),
		native: (backgroundMs: number) => native?.({ backgroundMs })
	};
}

describe('followResume', () => {
	it('hides presence while hidden and resumes with the time the page was hidden', () => {
		const s = setup();
		s.show('hidden');
		expect(s.hub.setVisible).toHaveBeenLastCalledWith(false);
		s.advance(10 * 60_000);
		s.show('hidden');
		s.show('visible');
		expect(s.hub.setVisible).toHaveBeenLastCalledWith(true);
		expect(s.hub.resume).toHaveBeenCalledExactlyOnceWith(10 * 60_000);
	});

	it('counts a page that starts hidden from the start', () => {
		const s = setup('hidden');
		expect(s.hub.setVisible).toHaveBeenCalledWith(false);
		s.advance(45_000);
		s.show('visible');
		expect(s.hub.resume).toHaveBeenCalledWith(45_000);
	});

	it('checks the connection when the network is back', () => {
		const s = setup();
		s.online();
		expect(s.hub.resume).toHaveBeenCalledWith(resumeCheckAfterMs);
	});

	it('takes the native app return from the background as a resume', () => {
		const s = setup();
		s.native(600_000);
		expect(s.hub.resume).toHaveBeenCalledWith(600_000);
		expect(s.hub.setVisible).toHaveBeenCalledWith(true);
	});

	it('stops listening', () => {
		const s = setup();
		s.stop();
		s.show('hidden');
		s.show('visible');
		s.online();
		expect(s.hub.resume).not.toHaveBeenCalled();
		expect(s.offNative).toHaveBeenCalledOnce();
	});
});

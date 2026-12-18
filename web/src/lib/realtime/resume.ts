import type { NativeBridge } from '#lib/native/bridge.ts';
import { resumeCheckAfterMs, type RealtimeHub } from './hub.svelte.ts';

/** What the resume handling listens to; tests pass stand-ins. */
export interface ResumeSources {
	document: Pick<Document, 'visibilityState' | 'addEventListener' | 'removeEventListener'>;
	window: Pick<Window, 'addEventListener' | 'removeEventListener'>;
	bridge: Pick<NativeBridge, 'onResume'>;
	now: () => number;
}

/**
 * The SPA's resume handling (spec 21 §6.4, D44), in the browser and the native apps alike:
 * - the page becomes hidden: the hub tells the server no presence (a hidden page shows no thread);
 * - the page becomes visible again: presence is sent again and the hub resumes with the time it was hidden;
 * - the browser is `online` again: the hub resumes as after a long absence (the network changed under it);
 * - the native app reports its return from the background (`onResume`), where a web view may not report visibility.
 * The hub reconnects what is down and checks what says it is up; a new connection emits `resynced`.
 * Returns the function that stops listening.
 */
export function followResume(
	hub: Pick<RealtimeHub, 'resume' | 'setVisible'>,
	sources: ResumeSources
): () => void {
	let hiddenSince: number | null = null;
	if (sources.document.visibilityState === 'hidden') {
		hiddenSince = sources.now();
		hub.setVisible(false);
	}

	const onVisibility = () => {
		if (sources.document.visibilityState === 'hidden') {
			hiddenSince ??= sources.now();
			hub.setVisible(false);
			return;
		}
		const hiddenMs = hiddenSince === null ? 0 : Math.max(0, sources.now() - hiddenSince);
		hiddenSince = null;
		hub.setVisible(true);
		void hub.resume(hiddenMs);
	};
	const onOnline = () => void hub.resume(resumeCheckAfterMs);

	sources.document.addEventListener('visibilitychange', onVisibility);
	sources.window.addEventListener('online', onOnline);
	const offNative = sources.bridge.onResume(({ backgroundMs }) => {
		hub.setVisible(sources.document.visibilityState !== 'hidden');
		void hub.resume(backgroundMs);
	});
	return () => {
		sources.document.removeEventListener('visibilitychange', onVisibility);
		sources.window.removeEventListener('online', onOnline);
		offNative();
	};
}

import { getContext, setContext } from 'svelte';
import { artifactFileUrl } from '#lib/api/artifacts.ts';
import { getConnection } from '#lib/api/client.ts';

/** Where a program is shown (spec 27 §6.3): decides what its actions do. */
export type OpenUiSurface = 'message' | 'question' | 'artifact' | 'widget';

/** What the components of one rendered program know about their host (spec 27 §6). */
export interface OpenUiHost {
	readonly surface: OpenUiSurface;
	/** The artifact version being shown, for `data/…` files (artifacts and widgets only). */
	readonly artifact?: { readonly artifactId: string; readonly version: number };
	/**
	 * The text of the control being clicked. Buttons and follow-ups set it right before they trigger their action,
	 * because lang-core's event of a `@ToAssistant` step carries only the message.
	 */
	pressed: string | null;
	/**
	 * Why `@ToAssistant` cannot send here (an artifact without a thread, or with an archived one): controls that send are
	 * disabled with it as their tooltip. Null: they send.
	 */
	readonly sendBlocked?: string | null;
}

/** Whether a control's action sends a message to the assistant (`@ToAssistant` in any of its steps). */
export function sendsToAssistant(action: unknown): boolean {
	const steps = (action as { steps?: { type?: string }[] } | null | undefined)?.steps;
	return Array.isArray(steps) && steps.some((step) => step?.type === 'continue_conversation');
}

const key = Symbol('openui-host');

export function setOpenUiHost(host: OpenUiHost): void {
	setContext(key, host);
}

export function getOpenUiHost(): OpenUiHost {
	return getContext<OpenUiHost | undefined>(key) ?? { surface: 'message', pressed: null };
}

/** A `data/…` path of an artifact, normalized; null for anything else (no `..`, no absolute paths). */
export function dataPath(path: string): string | null {
	const clean = path.trim().replace(/^\.\//, '');
	if (!clean.startsWith('data/') || clean.includes('\\')) return null;
	const parts = clean.split('/');
	if (parts.some((p) => p === '' || p === '.' || p === '..')) return null;
	return clean;
}

/** The URL of a `data/…` file of the shown artifact, or null outside artifacts and for other paths. */
export function artifactDataUrl(host: OpenUiHost, path: string): string | null {
	const clean = dataPath(path);
	if (!clean || !host.artifact) return null;
	return artifactFileUrl(host.artifact.artifactId, host.artifact.version, clean);
}

/** Image sources a program may use (spec 27 §4.3): otomo's files, data: images, and data/… files of an artifact. */
export function imageUrl(host: OpenUiHost, src: string): string | null {
	const value = src.trim();
	if (/^data:image\/(png|jpe?g|gif|webp|avif|svg\+xml);/i.test(value)) return value;
	if (value.startsWith('data/') || value.startsWith('./data/')) return artifactDataUrl(host, value);
	if (/^\/api\/(files|artifacts)\//.test(value) && !value.includes('..') && !value.includes('\\'))
		return `${getConnection().baseUrl}${value}`;
	return null;
}

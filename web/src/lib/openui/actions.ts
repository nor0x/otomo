import type { ActionEvent } from '@openuidev/svelte-lang';
import { navigateRoutes } from './library/schema.ts';
import { dataPath, type OpenUiSurface } from './host.ts';
import { OPENUI_LIMITS } from './limits.ts';

// What a click in a program asks otomo for (spec 27 §6.3). lang-core turns the action into an event; this checks it
// against the table and the limits of §4.4, and the surface decides what each kind does (OU-06).

export type OpenUiAction =
	| {
			kind: 'send';
			/** The control's text: the button label or the follow-up prompt. */
			label: string;
			/** What the user message says. */
			message: string;
			formName: string | null;
			formState: Record<string, unknown> | null;
			context: unknown;
	  }
	| { kind: 'openUrl'; url: string }
	| { kind: 'navigate'; route: (typeof navigateRoutes)[number]; id: string | null }
	| { kind: 'compose'; text: string }
	| { kind: 'copy'; text: string }
	| { kind: 'download'; path: string };

export type OpenUiActionResult = { action: OpenUiAction } | { refused: string };

const bytes = (value: unknown) =>
	value === undefined ? 0 : new TextEncoder().encode(JSON.stringify(value)).length;

const text = (value: unknown): string | null =>
	typeof value === 'string' && value.trim() ? value : null;

/** The checked action of a lang-core event; `label` is the text of the control that was clicked. */
export function toOpenUiAction(
	event: ActionEvent,
	label: string | null,
	surface: OpenUiSurface
): OpenUiActionResult {
	const params = event.params;
	const type: string = event.type;
	switch (type) {
		case 'continue_conversation': {
			const message = text(event.humanFriendlyMessage) ?? text(label);
			if (!message) return { refused: 'The action has no message.' };
			if (message.length > OPENUI_LIMITS.actionMessageChars)
				return {
					refused: `The message is longer than ${OPENUI_LIMITS.actionMessageChars} characters.`
				};
			const formState =
				event.formState && Object.keys(event.formState).length ? event.formState : null;
			if (
				bytes(formState) > OPENUI_LIMITS.actionPayloadBytes ||
				bytes(params.context) > OPENUI_LIMITS.actionPayloadBytes
			)
				return { refused: 'The form values or the context are too large.' };
			return {
				action: {
					kind: 'send',
					label: (text(label) ?? message).slice(0, OPENUI_LIMITS.actionLabelChars),
					message,
					formName: event.formName ?? null,
					formState,
					context: params.context ?? null
				}
			};
		}
		case 'open_url': {
			const url = text(params.url);
			if (!url || !URL.canParse(url) || new URL(url).protocol !== 'https:')
				return { refused: 'Only https: links open.' };
			return { action: { kind: 'openUrl', url } };
		}
		case 'Navigate': {
			const route = navigateRoutes.find((r) => r === params.route);
			if (!route) return { refused: `There is no route ${String(params.route)}.` };
			return { action: { kind: 'navigate', route, id: text(params.id) } };
		}
		case 'Compose': {
			const value = text(params.text);
			if (!value || value.length > OPENUI_LIMITS.actionMessageChars)
				return { refused: 'Compose needs text.' };
			return { action: { kind: 'compose', text: value } };
		}
		case 'Copy': {
			const value = text(params.text);
			if (!value) return { refused: 'Copy needs text.' };
			return { action: { kind: 'copy', text: value.slice(0, 10_000) } };
		}
		case 'Download': {
			if (surface !== 'artifact' && surface !== 'widget')
				return { refused: 'Downloads work in artifacts only.' };
			const path = typeof params.path === 'string' ? dataPath(params.path) : null;
			if (!path) return { refused: 'Only data/… files of the artifact can be downloaded.' };
			return { action: { kind: 'download', path } };
		}
		default:
			return { refused: `There is no action ${event.type}.` };
	}
}

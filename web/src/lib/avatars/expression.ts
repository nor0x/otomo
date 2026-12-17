import type { AvatomoMood, AvatomoReaction } from './avatomo.ts';

// What an avatar shows (spec 23 §6.2), computed from an agent's real state by pure functions. Alive, never fake: no
// expression shows work that is not happening.

/** Where an avatar looks; an Element is another avatar on screen, such as the delegate's. */
export type AvatarGaze = 'wander' | 'pointer' | 'viewer' | 'none' | Element;

export interface AgentExpression {
	mood: AvatomoMood;
	gaze: AvatarGaze;
	talking: boolean;
	/** A behaviour to enter: `alert` jumps and shows "!" on entering. */
	state?: 'alert';
	/** Grayscale 60 %: disabled and archived agents. */
	dimmed: boolean;
	/** Drawn static whatever the mode: archived agents. */
	still?: boolean;
}

export const neutralExpression: AgentExpression = {
	mood: 'neutral',
	gaze: 'wander',
	talking: false,
	dimmed: false
};

export type AgentStatusName = 'Idle' | 'Running' | 'WaitingForInput' | 'Error' | 'Disabled';

export interface ExpressionInput {
	status: AgentStatusName;
	currentActivity?: string | null;
	lastErrorCode?: string | null;
	/** Text of the agent's run is streaming in the open chat (chat view only). */
	streaming?: boolean;
	/**
	 * The agent waits on a `wait`-mode delegation: the delegate's avatar element when it is on screen, `true` when it
	 * is not, nothing when it does not delegate.
	 */
	delegatingTo?: Element | boolean | null;
	archived?: boolean;
}

/** The current-activity text the server writes while a model call runs (spec 17 §6.1). */
export const thinkingActivity = 'Thinking…';

function running(input: ExpressionInput): AgentExpression {
	if (input.delegatingTo) {
		const gaze = typeof input.delegatingTo === 'object' ? input.delegatingTo : 'none';
		return { mood: 'focused', gaze, talking: false, dimmed: false };
	}
	if (input.streaming) return { mood: 'neutral', gaze: 'viewer', talking: true, dimmed: false };
	const activity = input.currentActivity ?? '';
	if (activity.startsWith('Running ')) {
		return { mood: 'focused', gaze: 'none', talking: false, dimmed: false };
	}
	return { mood: 'thinking', gaze: 'wander', talking: false, dimmed: false };
}

/** The expression of an agent's state (spec 23 §6.2, one row per state). */
export function expressionFor(input: ExpressionInput): AgentExpression {
	if (input.archived)
		return { mood: 'sleep', gaze: 'none', talking: false, dimmed: true, still: true };
	switch (input.status) {
		case 'Running':
			return running(input);
		case 'WaitingForInput':
			return { mood: 'alert', gaze: 'pointer', talking: false, state: 'alert', dimmed: false };
		case 'Error':
			return { mood: 'sad', gaze: 'wander', talking: false, dimmed: false };
		case 'Disabled':
			return { mood: 'sleep', gaze: 'none', talking: false, dimmed: true };
		default:
			return neutralExpression;
	}
}

/** A one-shot reaction: an emote that ends by itself and/or an avatomo reaction. */
export interface AvatarReaction {
	emote?: { mood: AvatomoMood; ms: number };
	react?: AvatomoReaction;
}

export interface StatusSnapshot {
	status: AgentStatusName;
	lastErrorCode?: string | null;
}

/**
 * Reactions to a change of state (spec 23 §6.2): a run completed (Running → Idle without error) is happy and nods; a
 * failure (→ Error) shakes. `previous` null (the first state seen, or the first after a resync) never reacts.
 */
export function transitionsFor(
	previous: StatusSnapshot | null,
	next: StatusSnapshot
): AvatarReaction[] {
	if (!previous || previous.status === next.status) return [];
	if (next.status === 'Error') return [{ react: 'shake' }];
	if (
		(previous.status === 'Running' || previous.status === 'WaitingForInput') &&
		next.status === 'Idle' &&
		!next.lastErrorCode
	) {
		return [{ emote: { mood: 'happy', ms: 1500 }, react: 'nod' }];
	}
	return [];
}

/** Reactions to events (spec 23 §6.2): an artifact the agent published, a message the user sent it. */
export function reactionsFor(event: 'artifactPublished' | 'messageSent'): AvatarReaction[] {
	return event === 'artifactPublished'
		? [{ emote: { mood: 'love', ms: 1500 }, react: 'bounce' }]
		: [{ react: 'nod' }];
}

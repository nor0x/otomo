import type { AvatomoMood } from './avatomo.ts';

// What an avatar shows (spec 23 §6.2). `expressionFor` and `transitionsFor` compute it from an agent's real state.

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
}

export const neutralExpression: AgentExpression = {
	mood: 'neutral',
	gaze: 'wander',
	talking: false,
	dimmed: false
};

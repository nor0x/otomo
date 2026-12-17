import { MediaQuery } from 'svelte/reactivity';
import type { AvatarMotion } from '#lib/state/preferences.svelte.ts';
import type { AgentExpression } from './expression.ts';

// The avatar motion preference (spec 23 §6.3, D64) resolved for this device: `auto` is lively with a fine pointer and
// calm with a coarse one; `prefers-reduced-motion: reduce` caps lively and auto at calm.

export type ResolvedMotion = 'lively' | 'calm' | 'still';

export function resolveMotion(
	preference: AvatarMotion,
	device: { finePointer: boolean; reducedMotion: boolean }
): ResolvedMotion {
	if (preference === 'still') return 'still';
	if (preference === 'calm') return 'calm';
	if (device.reducedMotion) return 'calm';
	if (preference === 'lively') return 'lively';
	return device.finePointer ? 'lively' : 'calm';
}

/** Calm avatars do not follow the cursor: a `pointer` gaze becomes `viewer`. */
export function applyMotion(expression: AgentExpression, motion: ResolvedMotion): AgentExpression {
	if (motion !== 'lively' && expression.gaze === 'pointer')
		return { ...expression, gaze: 'viewer' };
	return expression;
}

/**
 * How strong reactions are: calm ones at 40 %. With `prefers-reduced-motion` avatomo already plays them at 40 %, so
 * they are not made smaller twice.
 */
export function reactionAmplitude(motion: ResolvedMotion, reducedMotion = false): number {
	return motion === 'lively' || reducedMotion ? 1 : 0.4;
}

class DeviceMotion {
	readonly #fine = new MediaQuery('pointer: fine', true);
	readonly #reduced = new MediaQuery('prefers-reduced-motion: reduce', false);

	get finePointer(): boolean {
		return this.#fine.current;
	}

	get reducedMotion(): boolean {
		return this.#reduced.current;
	}
}

let device: DeviceMotion | undefined;

/** The device's pointer and reduced-motion state, followed live. */
export function deviceMotion(): { finePointer: boolean; reducedMotion: boolean } {
	device ??= new DeviceMotion();
	return device;
}

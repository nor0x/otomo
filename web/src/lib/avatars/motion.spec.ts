import { describe, expect, it } from 'vitest';
import { applyMotion, reactionAmplitude, resolveMotion } from './motion.svelte.ts';
import { expressionFor } from './expression.ts';

const fine = { finePointer: true, reducedMotion: false };
const coarse = { finePointer: false, reducedMotion: false };
const reduced = { finePointer: true, reducedMotion: true };

describe('avatar motion (spec 23 §6.3)', () => {
	it('auto is lively with a fine pointer and calm with a coarse one', () => {
		expect(resolveMotion('auto', fine)).toBe('lively');
		expect(resolveMotion('auto', coarse)).toBe('calm');
	});

	it('prefers-reduced-motion caps lively and auto at calm, and leaves still alone', () => {
		expect(resolveMotion('lively', reduced)).toBe('calm');
		expect(resolveMotion('auto', reduced)).toBe('calm');
		expect(resolveMotion('still', reduced)).toBe('still');
		expect(resolveMotion('lively', coarse)).toBe('lively');
	});

	it('calm and still do not follow the cursor', () => {
		const waiting = expressionFor({ status: 'WaitingForInput' });
		expect(applyMotion(waiting, 'lively').gaze).toBe('pointer');
		expect(applyMotion(waiting, 'calm').gaze).toBe('viewer');
		expect(applyMotion(waiting, 'still').gaze).toBe('viewer');
		expect(applyMotion(waiting, 'calm').mood).toBe('alert');
	});

	it('calm reactions play at 40 %, but are not made smaller twice with reduced motion', () => {
		expect(reactionAmplitude('lively')).toBe(1);
		expect(reactionAmplitude('calm')).toBe(0.4);
		expect(reactionAmplitude('calm', true)).toBe(1);
	});
});

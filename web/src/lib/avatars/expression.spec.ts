import { describe, expect, it } from 'vitest';
import { expressionFor, neutralExpression, reactionsFor, transitionsFor } from './expression.ts';

describe('expressionFor (spec 23 §6.2)', () => {
	it('Idle: neutral, wandering', () => {
		expect(expressionFor({ status: 'Idle' })).toEqual(neutralExpression);
	});

	it('Running, model working: thinking, wandering', () => {
		expect(expressionFor({ status: 'Running', currentActivity: 'Thinking…' })).toMatchObject({
			mood: 'thinking',
			gaze: 'wander',
			talking: false
		});
	});

	it('Running without an activity yet counts as thinking', () => {
		expect(expressionFor({ status: 'Running', currentActivity: null }).mood).toBe('thinking');
	});

	it('Running, a tool runs: focused, looking at nothing', () => {
		expect(
			expressionFor({ status: 'Running', currentActivity: 'Running shell: npm test' })
		).toMatchObject({ mood: 'focused', gaze: 'none' });
	});

	it('Running, delegating: focused on the delegate on screen, else on nothing', () => {
		const delegate = { tagName: 'SPAN' } as unknown as Element;
		expect(
			expressionFor({ status: 'Running', currentActivity: 'Thinking…', delegatingTo: delegate })
		).toMatchObject({ mood: 'focused', gaze: delegate });
		expect(expressionFor({ status: 'Running', delegatingTo: true })).toMatchObject({
			mood: 'focused',
			gaze: 'none'
		});
	});

	it('Running, text streaming: neutral, looking at the viewer, talking', () => {
		expect(
			expressionFor({ status: 'Running', currentActivity: 'Thinking…', streaming: true })
		).toMatchObject({ mood: 'neutral', gaze: 'viewer', talking: true });
	});

	it('WaitingForInput: alert, follows the pointer, enters the alert state', () => {
		expect(expressionFor({ status: 'WaitingForInput' })).toMatchObject({
			mood: 'alert',
			gaze: 'pointer',
			state: 'alert'
		});
	});

	it('Error: sad, wandering', () => {
		expect(expressionFor({ status: 'Error', lastErrorCode: 'model_auth_failed' })).toMatchObject({
			mood: 'sad',
			gaze: 'wander',
			dimmed: false
		});
	});

	it('Disabled: asleep, dimmed', () => {
		expect(expressionFor({ status: 'Disabled' })).toMatchObject({
			mood: 'sleep',
			gaze: 'none',
			dimmed: true
		});
	});

	it('archived: static sleep, dimmed, whatever the status', () => {
		expect(expressionFor({ status: 'Running', archived: true })).toMatchObject({
			mood: 'sleep',
			dimmed: true,
			still: true
		});
	});
});

describe('transitionsFor (spec 23 §6.2)', () => {
	it('a run completed: happy for 1.5 s and a nod', () => {
		expect(transitionsFor({ status: 'Running' }, { status: 'Idle' })).toEqual([
			{ emote: { mood: 'happy', ms: 1500 }, react: 'nod' }
		]);
		expect(transitionsFor({ status: 'WaitingForInput' }, { status: 'Idle' })).toHaveLength(1);
	});

	it('Running to Idle with an error code is no completion', () => {
		expect(
			transitionsFor({ status: 'Running' }, { status: 'Idle', lastErrorCode: 'cancelled' })
		).toEqual([]);
	});

	it('a failure shakes', () => {
		expect(transitionsFor({ status: 'Running' }, { status: 'Error' })).toEqual([
			{ react: 'shake' }
		]);
		expect(transitionsFor({ status: 'Idle' }, { status: 'Error' })).toEqual([{ react: 'shake' }]);
	});

	it('the first state seen and an unchanged state never react', () => {
		expect(transitionsFor(null, { status: 'Idle' })).toEqual([]);
		expect(transitionsFor(null, { status: 'Error' })).toEqual([]);
		expect(transitionsFor({ status: 'Running' }, { status: 'Running' })).toEqual([]);
		expect(transitionsFor({ status: 'Idle' }, { status: 'Running' })).toEqual([]);
	});

	it('an artifact published: love for 1.5 s and a bounce; a message sent: a nod', () => {
		expect(reactionsFor('artifactPublished')).toEqual([
			{ emote: { mood: 'love', ms: 1500 }, react: 'bounce' }
		]);
		expect(reactionsFor('messageSent')).toEqual([{ react: 'nod' }]);
	});
});

import { describe, expect, it } from 'vitest';
import {
	findAgent,
	IntentError,
	routeFor,
	runIntent,
	setComposeDraft,
	takeComposeDraft
} from './intents.ts';

const a = '01900000-0000-7000-8000-000000000001';
const b = '01900000-0000-7000-8000-000000000002';

describe('intents', () => {
	it('build named routes only from IDs', () => {
		expect(routeFor('agent.chat', { agent: a })).toBe(`/agents/${a}/threads/new`);
		expect(routeFor('thread', { agent: a, id: b })).toBe(`/agents/${a}/threads/${b}`);
		expect(routeFor('inbox')).toBe('/inbox');
		expect(routeFor('thread', { agent: a })).toBeNull();
		expect(routeFor('agent', { agent: '../settings' })).toBeNull();
		expect(routeFor('/settings/secrets')).toBeNull();
	});

	it('find agents by slug or ID', () => {
		const agents = [{ id: a, slug: 'ada' }];
		expect(findAgent(agents, '@ada')?.id).toBe(a);
		expect(findAgent(agents, a)?.slug).toBe('ada');
		expect(findAgent(agents, '@bob')).toBeUndefined();
	});

	it('leave a compose draft for one agent, once', () => {
		setComposeDraft(a, 'x'.repeat(5000));
		expect(takeComposeDraft(b)).toBeNull();
		expect(takeComposeDraft(a)).toHaveLength(4000);
		expect(takeComposeDraft(a)).toBeNull();
	});

	it('leave a compose draft for one thread of an agent', () => {
		setComposeDraft(a, 'Pick Pro', 'thread-1');
		expect(takeComposeDraft(a)).toBeNull();
		expect(takeComposeDraft(a, 'thread-2')).toBeNull();
		expect(takeComposeDraft(a, 'thread-1')).toBe('Pick Pro');
		expect(takeComposeDraft(a, 'thread-1')).toBeNull();
	});
});

describe('runIntent', () => {
	const ada = { id: '01900000-0000-7000-8000-00000000000a', slug: 'ada' };
	function host() {
		const calls: string[] = [];
		return {
			calls,
			host: {
				agents: () => [ada],
				goto: (path: string) => calls.push(`goto ${path}`),
				openUrl: (url: string) => calls.push(`openUrl ${url}`),
				copy: (text: string) => calls.push(`copy ${text}`),
				notify: (text: string) => calls.push(`notify ${text}`)
			}
		};
	}

	it('navigates to named routes only', () => {
		const { calls, host: h } = host();
		runIntent('navigate', { to: 'agent', agent: '@ada' }, h);
		expect(calls).toEqual([`goto /agents/${ada.id}`]);
		expect(() => runIntent('navigate', { to: '/settings/../admin' }, h)).toThrow(IntentError);
	});

	it('compose fills in the composer and goes to a new thread; it never sends', () => {
		const { calls, host: h } = host();
		runIntent('compose', { agent: '@ada', text: 'Hi' }, h);
		expect(calls).toEqual([`goto /agents/${ada.id}/threads/new`]);
		expect(takeComposeDraft(ada.id)).toBe('Hi');
		expect(() => runIntent('compose', { text: 'x'.repeat(4001) }, h)).toThrow(/4000/);
	});

	it('openUrl, copy and notify ask the host, with limits', () => {
		const { calls, host: h } = host();
		runIntent('openUrl', { url: 'https://example.com' }, h);
		runIntent('copy', { text: 'abc' }, h);
		runIntent('notify', { text: 'Done' }, h);
		expect(calls).toEqual(['openUrl https://example.com', 'copy abc', 'notify Done']);
		expect(() => runIntent('openUrl', { url: 'javascript:alert(1)' }, h)).toThrow(IntentError);
		expect(() => runIntent('notify', { text: 'x'.repeat(201) }, h)).toThrow(IntentError);
		expect(() => runIntent('send', {}, h)).toThrow(/no intent/);
	});
});

import { describe, expect, it } from 'vitest';
import { findAgent, routeFor, setComposeDraft, takeComposeDraft } from './intents.ts';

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
});

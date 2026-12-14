import { describe, expect, it } from 'vitest';
import type { AgentSummary } from '#lib/api/agents.ts';
import type { HubEvent } from '#lib/realtime/hub.svelte.ts';
import { LiveAgentStatus, type AgentStatusData } from './live-agents.svelte.ts';

class FakeHub {
	handlers = new Map<string, (event: HubEvent<unknown>) => void>();
	on<T>(type: string, handler: (event: HubEvent<T>) => void): () => void {
		this.handlers.set(type, handler as (event: HubEvent<unknown>) => void);
		return () => this.handlers.delete(type);
	}
	emit(type: string, data: unknown) {
		this.handlers.get(type)?.({ type, data } as HubEvent<unknown>);
	}
}

const agent = (id: string): AgentSummary =>
	({
		id,
		name: id,
		slug: id,
		description: '',
		status: 'Idle',
		activeRunCount: 0,
		pendingInputCount: 0
	}) as AgentSummary;

describe('LiveAgentStatus', () => {
	it('lays the latest agent.status over the listed agents', () => {
		const hub = new FakeHub();
		const live = new LiveAgentStatus(hub);
		expect(live.merge([agent('a')])[0]).toMatchObject({ status: 'Idle', currentActivity: null });

		const update: AgentStatusData = {
			agentId: 'a',
			status: 'Running',
			activeRunCount: 1,
			pendingInputCount: 2,
			currentActivity: 'Fetching a page'
		};
		hub.emit('agent.status', update);
		hub.emit('agent.status', { ...update, agentId: 'unknown' });
		const [a, b] = live.merge([agent('a'), agent('b')]);
		expect(a).toMatchObject({
			status: 'Running',
			activeRunCount: 1,
			pendingInputCount: 2,
			currentActivity: 'Fetching a page'
		});
		expect(b).toMatchObject({ status: 'Idle', currentActivity: null });

		live.dispose();
		expect(hub.handlers.size).toBe(0);
	});

	it('keeps the current activity of the workspace status until an event replaces it', () => {
		const hub = new FakeHub();
		const live = new LiveAgentStatus(hub);
		const busy = { ...agent('a'), status: 'Running', currentActivity: 'Thinking…' } as AgentSummary;
		expect(live.merge([busy])[0].currentActivity).toBe('Thinking…');
		hub.emit('agent.status', {
			agentId: 'a',
			status: 'Idle',
			activeRunCount: 0,
			pendingInputCount: 0,
			currentActivity: null
		});
		expect(live.merge([busy])[0]).toMatchObject({ status: 'Idle', currentActivity: null });
	});
});

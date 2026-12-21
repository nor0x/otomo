import { getContext, setContext, type Snippet } from 'svelte';

/** What the open page adds to the agent space's one-row header on phones (spec 23 §7.3). */
export type AgentSpaceBarContent = {
	/** Under the agent's name, e.g. the chat's thread title. */
	subtitle?: Snippet;
	/** At the end of the row, e.g. the chat's actions. */
	actions?: Snippet;
};

/**
 * On phones the agent space shows one header row instead of the agent header above the chat header, so the
 * conversation gets the height. The page below the header fills in its parts of that row here.
 */
export class AgentSpaceBar {
	content = $state.raw<AgentSpaceBarContent | null>(null);

	/** Shows `content` in the row until the returned function is called. */
	claim(content: AgentSpaceBarContent): () => void {
		this.content = content;
		// A page that replaces this one may have claimed the row before this one is torn down.
		return () => {
			if (this.content === content) this.content = null;
		};
	}
}

const key = Symbol('agent-space-bar');

export function provideAgentSpaceBar(): AgentSpaceBar {
	return setContext(key, new AgentSpaceBar());
}

export function useAgentSpaceBar(): AgentSpaceBar | undefined {
	return getContext<AgentSpaceBar | undefined>(key);
}

/** Below this the agent space has the one-row header (Tailwind's `sm`). */
export const wideQuery = 'min-width: 640px';

// The agent the user talked to last, for the room's crew composer (spec 23 §7.2). Kept on this device only.

const key = 'otomo.lastAgent';

export function rememberLastAgent(agentId: string): void {
	try {
		localStorage.setItem(key, agentId);
	} catch {
		// No storage (private mode, tests): the composer falls back to the latest active agent.
	}
}

export function lastAgent(): string | null {
	try {
		return localStorage.getItem(key);
	} catch {
		return null;
	}
}

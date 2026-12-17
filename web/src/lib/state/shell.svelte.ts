/** Shell UI state shared by the layout, palette and pages. */
class ShellState {
	paletteOpen = $state(false);
	shortcutsOpen = $state(false);
	/** The expanded rail over the content (tablets, spec 23 §7.1). */
	navOpen = $state(false);
	/** The Library's pages as a sheet (phones). */
	libraryOpen = $state(false);
	/** The agent switcher sheet (phones, spec 23 §7.1). */
	switcherOpen = $state(false);
	rightPanelOpen = $state(false);
	/** The agent's thread list as a sheet (below the desktop breakpoint). */
	threadListOpen = $state(false);
	/** What the right panel shows; null = the empty panel. */
	panel = $state<RightPanelContent | null>(null);

	/** Opens the right panel with an agent's sandbox terminal, files or browser (spec 19 §6.3, spec 09 §7, spec 10 §7). */
	openSandbox(agentId: string, tab: SandboxPanelTab) {
		this.panel = { kind: 'sandbox', agentId, tab };
		this.rightPanelOpen = true;
	}

	/**
	 * Opens the right panel with a thread's artifacts (spec 14 §7): the list, or one artifact (at a version, given by
	 * its id) when `artifactId` is set.
	 */
	openArtifacts(threadId: string | null, artifactId?: string, versionId?: string) {
		this.panel = { kind: 'artifacts', threadId, artifactId, versionId };
		this.rightPanelOpen = true;
	}

	/** Opens the right panel with the trace of a thread's runs (spec 18 §7): the newest, or `runId`. */
	openTrace(agentId: string, threadId: string | null, runId?: string) {
		this.panel = { kind: 'trace', agentId, threadId, runId: runId ?? null };
		this.rightPanelOpen = true;
	}
}

export type SandboxPanelTab = 'terminal' | 'files' | 'browser';
export type RightPanelContent =
	| { kind: 'sandbox'; agentId: string; tab: SandboxPanelTab }
	| { kind: 'artifacts'; threadId: string | null; artifactId?: string; versionId?: string }
	| { kind: 'trace'; agentId: string; threadId: string | null; runId: string | null };

export const shell = new ShellState();

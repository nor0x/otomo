/** Shell UI state shared by the layout, palette and pages. */
class ShellState {
	paletteOpen = $state(false);
	shortcutsOpen = $state(false);
	navOpen = $state(false);
	rightPanelOpen = $state(false);
	/** The agent's thread list as a sheet (below the desktop breakpoint). */
	threadListOpen = $state(false);
	/** What the right panel shows; null = the empty panel. */
	panel = $state<RightPanelContent | null>(null);

	/** Opens the right panel with an agent's sandbox terminal or files (spec 19 §6.3, spec 09 §7). */
	openSandbox(agentId: string, tab: SandboxPanelTab) {
		this.panel = { kind: 'sandbox', agentId, tab };
		this.rightPanelOpen = true;
	}
}

export type SandboxPanelTab = 'terminal' | 'files';
export type RightPanelContent = { kind: 'sandbox'; agentId: string; tab: SandboxPanelTab };

export const shell = new ShellState();

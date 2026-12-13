/** Shell UI state shared by the layout, palette and pages. */
class ShellState {
	paletteOpen = $state(false);
	shortcutsOpen = $state(false);
	navOpen = $state(false);
	rightPanelOpen = $state(false);
	/** The agent's thread list as a sheet (below the desktop breakpoint). */
	threadListOpen = $state(false);
}

export const shell = new ShellState();

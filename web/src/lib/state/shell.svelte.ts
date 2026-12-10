/** Shell UI state shared by the layout, palette and pages. */
class ShellState {
	paletteOpen = $state(false);
	shortcutsOpen = $state(false);
	navOpen = $state(false);
	rightPanelOpen = $state(false);
}

export const shell = new ShellState();

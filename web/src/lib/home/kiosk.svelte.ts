// Kiosk mode (spec 26 §6.5): the home design full-screen without the rail, for wall displays. `/?kiosk` turns it on
// for the tab; Esc (or the overlay's button) leaves it. It is never set by a design or an agent.

class Kiosk {
	on = $state(false);

	/** Shows the browser's own full screen too, when the platform allows it (needs a user gesture). */
	async fullscreen(): Promise<void> {
		if (typeof document === 'undefined' || document.fullscreenElement) return;
		await document.documentElement.requestFullscreen?.().catch(() => {});
	}

	enter(): void {
		this.on = true;
	}

	leave(): void {
		this.on = false;
		if (typeof document !== 'undefined' && document.fullscreenElement) {
			void document.exitFullscreen().catch(() => {});
		}
	}
}

export const kiosk = new Kiosk();

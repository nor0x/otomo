// Per-tab budgets of spec 26 §6.8 and §4.4: at most 4 live screens (more show snapshots) and 8 script block frames
// (more wait for a slot). A block holds a slot while it streams or while its frame is loaded.

export const maxLiveScreens = 4;
export const maxScriptFrames = 8;

export class Budget {
	holders = $state<symbol[]>([]);

	constructor(readonly size: number) {}

	/** Takes a slot if one is free. */
	acquire(holder: symbol): boolean {
		if (this.holders.includes(holder)) return true;
		if (this.holders.length >= this.size) return false;
		this.holders.push(holder);
		return true;
	}

	release(holder: symbol): void {
		this.holders = this.holders.filter((h) => h !== holder);
	}
}

export const screenBudget = new Budget(maxLiveScreens);
export const scriptBudget = new Budget(maxScriptFrames);

// At most 4 live screens per tab (spec 26 §6.8); more show snapshots. A screen holds a slot while it streams.

export const maxLiveScreens = 4;

class ScreenBudget {
	holders = $state<symbol[]>([]);

	/** Takes a slot if one is free. */
	acquire(holder: symbol): boolean {
		if (this.holders.includes(holder)) return true;
		if (this.holders.length >= maxLiveScreens) return false;
		this.holders.push(holder);
		return true;
	}

	release(holder: symbol): void {
		this.holders = this.holders.filter((h) => h !== holder);
	}
}

export const screenBudget = new ScreenBudget();

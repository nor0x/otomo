import { SvelteSet } from 'svelte/reactivity';

// The per-page count of living avatars (spec 23 §6.3, D64): at most 40 are animated at once; the others are static.
// A living avatar holds its place while it is mounted. One that found the budget full waits, and gets a place when one
// is given back (holders are reactive, so a waiting avatar's effect runs again).

export const liveLimit = 40;

export class LiveBudget {
	readonly limit: number;
	readonly #holders = new SvelteSet<symbol>();

	constructor(limit = liveLimit) {
		this.limit = limit;
	}

	get used(): number {
		return this.#holders.size;
	}

	/** True when `holder` has a place: it had one, or there was room. */
	claim(holder: symbol): boolean {
		if (this.#holders.has(holder)) return true;
		if (this.#holders.size >= this.limit) return false;
		this.#holders.add(holder);
		return true;
	}

	release(holder: symbol): void {
		this.#holders.delete(holder);
	}
}

export const liveBudget = new LiveBudget();

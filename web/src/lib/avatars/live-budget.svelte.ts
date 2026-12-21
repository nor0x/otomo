import { SvelteSet } from 'svelte/reactivity';

// The per-page count of living avatars (spec 23 §6.3, D64): at most 40 are animated at once; the others are static.
// A living avatar holds its place while it is mounted. One that found the budget full waits, and gets a place when one
// is given back (holders are reactive, so a waiting avatar's effect runs again). The rail's avatars yield: with the
// budget full, an avatar of the page takes the place of the rail avatar that claimed last (the lowest in its list), which
// waits again. A workspace with more than 40 agents would otherwise leave every avatar of the page static.

export const liveLimit = 40;

export class LiveBudget {
	readonly limit: number;
	readonly #holders = new SvelteSet<symbol>();
	/** Holders that give their place to one that does not yield, in claim order. */
	// eslint-disable-next-line svelte/prefer-svelte-reactivity -- bookkeeping; `#holders` is the reactive part
	readonly #yielding = new Set<symbol>();

	constructor(limit = liveLimit) {
		this.limit = limit;
	}

	get used(): number {
		return this.#holders.size;
	}

	/**
	 * True when `holder` has a place: it had one, there was room, or (unless it `yields` itself) a yielding holder gave
	 * it its place.
	 */
	claim(holder: symbol, yields = false): boolean {
		if (this.#holders.has(holder)) return true;
		if (this.#holders.size >= this.limit) {
			const last = yields ? undefined : [...this.#yielding].at(-1);
			if (last === undefined) return false;
			this.release(last);
		}
		this.#holders.add(holder);
		if (yields) this.#yielding.add(holder);
		return true;
	}

	release(holder: symbol): void {
		this.#holders.delete(holder);
		this.#yielding.delete(holder);
	}
}

export const liveBudget = new LiveBudget();

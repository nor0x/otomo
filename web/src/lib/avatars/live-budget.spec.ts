import { describe, expect, it } from 'vitest';
import { LiveBudget, liveLimit } from './live-budget.svelte.ts';

describe('live budget', () => {
	it('allows 40 living avatars and falls back to static past that', () => {
		expect(liveLimit).toBe(40);
		const budget = new LiveBudget();
		const holders = Array.from({ length: 41 }, () => Symbol('avatar'));
		const granted = holders.map((h) => budget.claim(h));
		expect(granted.filter(Boolean)).toHaveLength(40);
		expect(granted[40]).toBe(false);
		expect(budget.used).toBe(40);
	});

	it('keeps a place for its holder and gives freed places to the next', () => {
		const budget = new LiveBudget(2);
		const [a, b, c] = [Symbol('a'), Symbol('b'), Symbol('c')];
		expect(budget.claim(a)).toBe(true);
		expect(budget.claim(a)).toBe(true);
		expect(budget.claim(b)).toBe(true);
		expect(budget.claim(c)).toBe(false);
		budget.release(a);
		expect(budget.claim(c)).toBe(true);
		expect(budget.used).toBe(2);
		budget.release(Symbol('unknown'));
		expect(budget.used).toBe(2);
	});

	it("gives the rail's last place to an avatar of the page when full", () => {
		const budget = new LiveBudget(2);
		const [rail1, rail2, page, rail3] = [Symbol('r1'), Symbol('r2'), Symbol('p'), Symbol('r3')];
		expect(budget.claim(rail1, true)).toBe(true);
		expect(budget.claim(rail2, true)).toBe(true);
		expect(budget.claim(page)).toBe(true);
		expect(budget.claim(rail2, true)).toBe(false);
		expect(budget.claim(rail1, true)).toBe(true);
		// A yielding avatar never takes another's place.
		expect(budget.claim(rail3, true)).toBe(false);
		expect(budget.used).toBe(2);
		// The page avatar leaves: the waiting rail avatar gets its place back.
		budget.release(page);
		expect(budget.claim(rail2, true)).toBe(true);
	});

	it('leaves page avatars static past the limit when no rail avatar is left to yield', () => {
		const budget = new LiveBudget(2);
		const [rail, a, b, c] = [Symbol('r'), Symbol('a'), Symbol('b'), Symbol('c')];
		budget.claim(rail, true);
		expect(budget.claim(a)).toBe(true);
		expect(budget.claim(b)).toBe(true);
		expect(budget.claim(c)).toBe(false);
		expect(budget.claim(rail, true)).toBe(false);
	});
});

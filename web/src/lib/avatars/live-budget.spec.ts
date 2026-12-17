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
});

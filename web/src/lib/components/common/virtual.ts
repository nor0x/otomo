/**
 * Index of the first row whose bottom edge is below `y`, given `offsets[i]` = top of row `i` and `offsets[n]` = total
 * height (the virtual list's row lookup).
 */
export function firstVisible(offsets: readonly number[], y: number): number {
	let lo = 0;
	let hi = offsets.length - 1;
	while (lo < hi) {
		const mid = (lo + hi) >> 1;
		if (offsets[mid + 1] <= y) lo = mid + 1;
		else hi = mid;
	}
	return Math.min(lo, Math.max(0, offsets.length - 2));
}

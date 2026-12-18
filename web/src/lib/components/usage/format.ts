// Formatting for usage and trace views (spec 18 §7).
import { formatDate } from '#lib/i18n/format.ts';

/** A local date `yyyy-MM-dd` (already in the workspace's zone) as a short day: "Dec 9". */
export function shortDay(day: string): string {
	const [y, m, d] = day.split('-').map(Number);
	if (!y || !m || !d) return day;
	return formatDate(Date.UTC(y, m - 1, d), {
		month: 'short',
		day: 'numeric',
		timeZone: 'UTC'
	});
}

/** Micro-USD as dollars. */
export function microUsd(value: number): number {
	return value / 1_000_000;
}

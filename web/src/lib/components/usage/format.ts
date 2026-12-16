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

/** A duration in milliseconds: "320 ms", "4.2 s", "3 min 5 s", "2 h 4 min". */
export function formatDuration(ms: number | null | undefined): string {
	if (ms === null || ms === undefined || !Number.isFinite(ms)) return '–';
	if (ms < 1000) return `${Math.round(ms)} ms`;
	const s = ms / 1000;
	if (s < 60) return `${s < 10 ? s.toFixed(1) : Math.round(s)} s`;
	const min = Math.floor(s / 60);
	if (min < 60) return `${min} min ${Math.round(s - min * 60)} s`;
	const h = Math.floor(min / 60);
	return `${h} h ${min - h * 60} min`;
}

/** Micro-USD as dollars. */
export function microUsd(value: number): number {
	return value / 1_000_000;
}

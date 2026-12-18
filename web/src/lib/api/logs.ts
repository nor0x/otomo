import { api, unwrap, type Schemas } from './client.ts';

// The database log (spec 18 §5.3, §7): newest first, filtered, paged by cursor; the live tail polls the first page.

export type LogEvent = Schemas['LogEventDto'];
export type LogLevel = Schemas['LogLevelName'];
export type LogPage = Schemas['CursorPageOfLogEventDto'];

export const logLevels: LogLevel[] = [
	'Trace',
	'Debug',
	'Information',
	'Warning',
	'Error',
	'Critical'
];

/** How far back the list goes. */
export type LogRange = '15m' | '1h' | '24h' | '7d' | 'all';
export const logRanges: LogRange[] = ['15m', '1h', '24h', '7d', 'all'];

const rangeMs: Record<Exclude<LogRange, 'all'>, number> = {
	'15m': 15 * 60_000,
	'1h': 60 * 60_000,
	'24h': 24 * 60 * 60_000,
	'7d': 7 * 24 * 60 * 60_000
};

export interface LogFilter {
	agentId?: string;
	runId?: string;
	sandboxId?: string;
	/** The lowest level shown. */
	level?: LogLevel;
	q?: string;
	range: LogRange;
}

/** Rows kept in the list at most; older rows fall off while the tail runs. */
export const maxRows = 5000;
export const pageLimit = 200;
export const tailIntervalMs = 2000;

export const logQueryKeys = {
	all: ['logs'] as const,
	list: (filter: LogFilter) => ['logs', filter] as const
};

export function listLogs(
	filter: LogFilter,
	cursor?: string,
	now: Date = new Date()
): Promise<LogPage> {
	const from =
		filter.range === 'all'
			? undefined
			: new Date(now.getTime() - rangeMs[filter.range]).toISOString();
	return unwrap(
		api.GET('/api/logs', {
			params: {
				query: {
					agentId: filter.agentId,
					runId: filter.runId,
					sandboxId: filter.sandboxId,
					level: filter.level,
					q: filter.q?.trim() || undefined,
					from,
					cursor,
					limit: pageLimit
				}
			}
		})
	);
}

/**
 * The list after a tail poll: the newest page's rows that are newer than the list's newest row go on top (IDs follow
 * the order events were logged in), capped at {@link maxRows}. Returns the same array when nothing is new.
 */
export function mergeNewer(rows: readonly LogEvent[], newest: readonly LogEvent[]): LogEvent[] {
	const top = rows.length ? rows[0].id : -1;
	const fresh = newest.filter((e) => e.id > top);
	if (!fresh.length) return rows as LogEvent[];
	return [...fresh, ...rows].slice(0, maxRows);
}

/** Older rows from the next page, without duplicates. */
export function appendOlder(rows: readonly LogEvent[], older: readonly LogEvent[]): LogEvent[] {
	const bottom = rows.length ? rows[rows.length - 1].id : Number.MAX_SAFE_INTEGER;
	return [...rows, ...older.filter((e) => e.id < bottom)].slice(0, maxRows);
}

/** Time of day with milliseconds, in the browser's zone (dates appear in the details). */
export function logTime(timestamp: string): string {
	const d = new Date(timestamp);
	const pad = (n: number, w = 2) => String(n).padStart(w, '0');
	return `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`;
}

/** Properties as indented JSON text (rendered as text, never HTML). */
export function propertiesText(event: LogEvent): string | null {
	const p = event.properties;
	if (p === null || p === undefined) return null;
	if (typeof p === 'object' && Object.keys(p).length === 0) return null;
	return JSON.stringify(p, null, 2);
}

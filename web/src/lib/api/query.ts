import {
	QueryClient,
	type InvalidateOptions,
	type InvalidateQueryFilters,
	type QueryClientConfig,
	type QueryKey
} from '@tanstack/svelte-query';
import { ApiError } from './errors.ts';

/**
 * A query client whose invalidations are never lost. Invalidating a query whose first fetch is still running reuses
 * that fetch (only a query that has data restarts it), so a realtime event saying "this changed" during a page's first
 * load would leave the page with what the fetch read before the change. Such a query is invalidated again once its
 * fetch has ended.
 */
export class EventSafeQueryClient extends QueryClient {
	/** Queries to invalidate again once their running first fetch has ended, with the refetch type asked for. */
	readonly #again = new WeakMap<object, InvalidateQueryFilters['refetchType']>();

	constructor(config?: QueryClientConfig) {
		super(config);
		this.getQueryCache().subscribe((event) => {
			const query: { queryKey: QueryKey; state: { fetchStatus: string } } = event.query;
			if (event.type !== 'updated' || query.state.fetchStatus !== 'idle' || !this.#again.has(query))
				return;
			const refetchType = this.#again.get(query);
			this.#again.delete(query);
			void this.invalidateQueries({ queryKey: query.queryKey, exact: true, refetchType });
		});
	}

	override invalidateQueries<TTaggedQueryKey extends QueryKey = QueryKey>(
		filters?: InvalidateQueryFilters<TTaggedQueryKey>,
		options?: InvalidateOptions
	): Promise<void> {
		for (const query of this.getQueryCache().findAll(filters)) {
			if (query.state.fetchStatus !== 'idle' && query.state.data === undefined)
				this.#again.set(query, filters?.refetchType);
		}
		return super.invalidateQueries(filters, options);
	}
}

/** TanStack Query client for REST data (spec 19 §5.3). Client errors (4xx) are not retried. */
export function createQueryClient(): QueryClient {
	return new EventSafeQueryClient({
		defaultOptions: {
			queries: {
				staleTime: 30_000,
				refetchOnWindowFocus: false,
				retry: (failureCount, error) =>
					!(error instanceof ApiError && error.status >= 400 && error.status < 500) &&
					failureCount < 2
			}
		}
	});
}

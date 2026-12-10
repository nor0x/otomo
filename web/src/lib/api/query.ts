import { QueryClient } from '@tanstack/svelte-query';
import { ApiError } from './errors.ts';

/** TanStack Query client for REST data (spec 19 §5.3). Client errors (4xx) are not retried. */
export function createQueryClient(): QueryClient {
	return new QueryClient({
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

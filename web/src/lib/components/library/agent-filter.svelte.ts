import { goto } from '$app/navigation';
import { page } from '$app/state';

/**
 * The `?agent=<id>` filter of a Library page (spec 23 §7.7): read from the URL, so links can open a page filtered to
 * one agent, and written back with `replaceState` so the filter survives a reload without adding history entries.
 */
export function useAgentFilter(): { readonly id: string; set: (id: string) => void } {
	return {
		get id() {
			return page.url.searchParams.get('agent') ?? '';
		},
		set(id: string) {
			const pairs = [...page.url.searchParams].filter(([key]) => key !== 'agent');
			if (id) pairs.push(['agent', id]);
			const search = pairs
				.map(([key, value]) => `${encodeURIComponent(key)}=${encodeURIComponent(value)}`)
				.join('&');
			void goto(`${page.url.pathname}${search ? `?${search}` : ''}`, { replaceState: true });
		}
	};
}

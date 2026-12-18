<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { updated } from '$app/state';
	import {
		dismissedVersion,
		dismissVersion,
		getServerUpdate,
		serverUpdateQueryKey,
		serverUpdateRefetchMs
	} from '#lib/api/server-update.ts';
	import { getBridge } from '#lib/native/index.ts';
	import { session } from '#lib/state/session.svelte.ts';
	import ServerUpdateBanner from './server-update-banner.svelte';

	// The shell's server update banner (spec 25 §6.2): servers in server mode only (the desktop app updates its own),
	// read when the shell loads and every hour; the new-build banner (§6.3) wins when both would show.
	const enabled = $derived(session.meta?.mode === 'server');
	const query = createQuery(() => ({
		queryKey: serverUpdateQueryKey,
		queryFn: getServerUpdate,
		enabled,
		refetchInterval: serverUpdateRefetchMs,
		staleTime: serverUpdateRefetchMs / 2
	}));
	let dismissed = $state(dismissedVersion());

	function dismiss(version: string) {
		dismissVersion(version);
		dismissed = version;
	}
</script>

{#if enabled && !(updated.current && !getBridge().isNative)}
	<ServerUpdateBanner
		state={query.data}
		{dismissed}
		ondismiss={dismiss}
		openExternal={(url: string) => void getBridge().openExternal(url)}
	/>
{/if}

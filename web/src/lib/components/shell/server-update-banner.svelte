<script lang="ts">
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { bannerShown, type ServerUpdate } from '#lib/api/server-update.ts';

	/**
	 * The shell's banner while a newer otomo release exists for this server (spec 25 §6.2): "How to update" opens
	 * Settings → About, "What's new" the release page, "Later" hides it until a newer version appears.
	 */
	let {
		state,
		dismissed,
		ondismiss,
		openExternal
	}: {
		state: ServerUpdate | undefined;
		dismissed: string | null;
		ondismiss: (version: string) => void;
		openExternal: (url: string) => void;
	} = $props();
</script>

{#if state && bannerShown(state, dismissed)}
	<div
		class="flex flex-wrap items-center gap-3 border-b bg-primary/10 px-4 py-2 text-sm lg:pr-14"
		role="status"
		data-testid="server-update-banner"
	>
		<span class="min-w-0 flex-1">
			{t('serverUpdate.banner', { latest: state.latestVersion ?? '' })}
		</span>
		<Button size="sm" href="/settings/about" data-testid="server-update-banner-how">
			{t('serverUpdate.howToUpdate')}
		</Button>
		{#if state.releaseUrl}
			<Button size="sm" variant="outline" onclick={() => openExternal(state.releaseUrl!)}>
				{t('serverUpdate.whatsNew')}
			</Button>
		{/if}
		<Button
			size="sm"
			variant="ghost"
			onclick={() => ondismiss(state.latestVersion!)}
			data-testid="server-update-banner-later"
		>
			{t('update.later')}
		</Button>
	</div>
{/if}

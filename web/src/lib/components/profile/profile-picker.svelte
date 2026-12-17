<script lang="ts">
	import type { Snippet } from 'svelte';
	import type { PickItem } from './pick-item.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import { t } from '#lib/i18n/t.ts';

	// A dialog that picks one item to add to the agent (a skill, a knowledge base) for the profile's quick changes
	// (spec 23 §7.4). Items the agent already has are not offered.

	let {
		open = $bindable(false),
		title,
		items,
		loading = false,
		busy = false,
		empty,
		onpick,
		footer
	}: {
		open?: boolean;
		title: string;
		items: PickItem[];
		loading?: boolean;
		busy?: boolean;
		empty: string;
		onpick: (item: PickItem) => void;
		footer?: Snippet;
	} = $props();

	let filter = $state('');
	$effect(() => {
		if (!open) filter = '';
	});
	const shown = $derived(
		items.filter((item) => item.name.toLowerCase().includes(filter.trim().toLowerCase()))
	);
</script>

<Dialog bind:open {title}>
	<div class="flex flex-col gap-3 p-5" data-testid="profile-picker">
		<!-- The dialog's accessible title is its sr-only Dialog.Title; this is the visible copy. -->
		<p class="text-base font-semibold" aria-hidden="true">{title}</p>
		{#if items.length > 6}
			<Input
				bind:value={filter}
				placeholder={t('profile.filter')}
				aria-label={t('profile.filter')}
			/>
		{/if}
		{#if loading}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{:else if shown.length === 0}
			<p class="text-sm text-muted-foreground">{empty}</p>
		{:else}
			<ul class="flex max-h-80 flex-col gap-1 overflow-y-auto">
				{#each shown as item (item.id)}
					<li>
						<button
							type="button"
							class="flex w-full flex-col items-start rounded-md px-3 py-2 text-left hover:bg-muted disabled:opacity-50"
							disabled={busy}
							data-testid="profile-pick"
							onclick={() => onpick(item)}
						>
							<span class="text-sm font-medium">{item.name}</span>
							{#if item.description}
								<span class="line-clamp-2 text-xs text-muted-foreground">{item.description}</span>
							{/if}
						</button>
					</li>
				{/each}
			</ul>
		{/if}
		<div class="flex items-center justify-between gap-2">
			<div>{@render footer?.()}</div>
			<Button variant="ghost" onclick={() => (open = false)}>{t('common.cancel')}</Button>
		</div>
	</div>
</Dialog>

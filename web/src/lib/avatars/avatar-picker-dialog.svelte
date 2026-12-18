<script lang="ts">
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';
	import AvatarPicker from './avatar-picker.svelte';
	import { Avatomo } from './avatomo.ts';

	// "Change look" (spec 23 §7.5, §7.8): the avatar picker in a dialog; Save hands over the seed and its color.

	let {
		open = $bindable(false),
		seed,
		agentId = null,
		onsave
	}: {
		open?: boolean;
		seed: string;
		agentId?: string | null;
		onsave: (look: { avatarSeed: string; color: string }) => void;
	} = $props();

	let chosen = $state('');

	$effect(() => {
		if (open) chosen = seed;
	});

	function save() {
		onsave({ avatarSeed: chosen, color: Avatomo.traits(chosen).colors.base });
		open = false;
	}
</script>

<Dialog bind:open title={t('avatars.picker.title')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('avatars.picker.title')}</h2>
		{#if open && chosen}
			<AvatarPicker bind:seed={chosen} {agentId} />
		{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (open = false)}>{t('common.cancel')}</Button>
			<Button onclick={save} data-testid="avatar-save">{t('common.save')}</Button>
		</div>
	</div>
</Dialog>

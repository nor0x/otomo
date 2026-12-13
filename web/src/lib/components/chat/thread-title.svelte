<script lang="ts">
	import { tick, untrack } from 'svelte';
	import { t } from '#lib/i18n/t.ts';

	// The thread title in the chat header; click (or Rename in the menu) to edit, Enter saves, Esc cancels.

	let {
		title,
		editing = $bindable(false),
		onsave
	}: { title: string; editing?: boolean; onsave: (title: string) => Promise<boolean> } = $props();

	let draft = $state('');
	let input = $state<HTMLInputElement>();
	let saving = $state(false);

	$effect(() => {
		if (!editing) return;
		draft = untrack(() => title);
		void tick().then(() => input?.select());
	});

	async function save() {
		const next = draft.trim();
		if (!next || next === title) {
			editing = false;
			return;
		}
		saving = true;
		try {
			if (await onsave(next)) editing = false;
		} finally {
			saving = false;
		}
	}
</script>

{#if editing}
	<input
		bind:this={input}
		bind:value={draft}
		maxlength={200}
		disabled={saving}
		aria-label={t('chat.thread.titleLabel')}
		class="-ml-1 w-full max-w-md rounded border bg-surface px-1 text-xs outline-none focus:ring-2 focus:ring-ring"
		onkeydown={(event) => {
			if (event.key === 'Enter') {
				event.preventDefault();
				void save();
			} else if (event.key === 'Escape') {
				event.preventDefault();
				editing = false;
			}
		}}
		onblur={() => void save()}
	/>
{:else}
	<button
		type="button"
		class="-ml-1 max-w-full truncate rounded px-1 text-left text-xs text-muted-foreground hover:bg-muted hover:text-foreground"
		title={t('chat.thread.rename')}
		onclick={() => (editing = true)}
		data-testid="thread-title"
	>
		{title || t('chat.newThread')}
	</button>
{/if}

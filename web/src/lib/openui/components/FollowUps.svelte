<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { getOpenUIContext } from '@openuidev/svelte-lang';
	import { getOpenUiHost } from '../host.ts';

	let { props }: ComponentRenderProps<PropsOf<'FollowUps'>> = $props();

	const ui = getOpenUIContext();
	const host = getOpenUiHost();

	function ask(prompt: string) {
		host.pressed = prompt;
		void ui.triggerAction(prompt);
	}
</script>

<div class="flex flex-wrap gap-2" data-ou="FollowUps">
	{#each props.prompts as prompt, index (index)}
		<button
			type="button"
			class="rounded-full border bg-surface px-3 py-1 text-left text-sm hover:bg-muted disabled:opacity-50"
			disabled={ui.isStreaming || !!host.sendBlocked}
			title={host.sendBlocked ?? undefined}
			onclick={() => ask(prompt)}
		>
			{prompt}
		</button>
	{/each}
</div>

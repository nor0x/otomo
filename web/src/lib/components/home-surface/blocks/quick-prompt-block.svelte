<script lang="ts">
	import QuickPromptWidget from '#lib/components/home/widgets/quick-prompt-widget.svelte';
	import { stringOption } from '#lib/home/block-context.ts';
	import { getRoomData } from '#lib/home/room-data.svelte.ts';
	import { findAgent } from '#lib/home/intents.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `quick-prompt` (spec 26 §5.4): the spec 20 `quickPrompt` widget.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const room = getRoomData();
	const agent = $derived(findAgent(room.agents, options.agent));
</script>

{#if agent}
	<QuickPromptWidget
		agentId={agent.id}
		agents={room.agents}
		placeholder={stringOption(options, 'placeholder')}
	/>
{:else if !room.status.isPending}
	<BlockNote kind="notFound">
		{t('home.block.agentNotFound', { ref: stringOption(options, 'agent') ?? '' })}
	</BlockNote>
{/if}

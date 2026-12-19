<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import MentionChip from '#lib/components/chat/mention-chip.svelte';

	let { props }: ComponentRenderProps<PropsOf<'AgentChip'>> = $props();
</script>

<span data-ou="AgentChip"><MentionChip slug={props.slug} /></span>

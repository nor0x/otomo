<script lang="ts">
	import type { ApprovalPayload, InputRequest, QuestionPayload } from '#lib/api/inputs.ts';
	import InputRequestCard from '#lib/components/inputs/input-request-card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The spec 15 card in a dialog outside the home surface (spec 26 §6.6): the design's CSS does not reach it.

	let {
		request = $bindable(null),
		agentName = ''
	}: { request?: InputRequest | null; agentName?: string } = $props();

	let open = $derived(request !== null);
</script>

<Dialog
	bind:open={() => open, (value) => (!value ? (request = null) : undefined)}
	title={t('home.approval.title')}
	class="p-4"
>
	{#if request}
		<div data-testid="home-approval-dialog">
			<InputRequestCard
				id={request.id}
				payload={request.payload as ApprovalPayload | QuestionPayload}
				{agentName}
				onresolved={() => (request = null)}
			/>
		</div>
	{/if}
</Dialog>

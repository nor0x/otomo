<script lang="ts">
	import { tick, type Snippet } from 'svelte';
	import { ArrowDown, LoaderCircle } from '@lucide/svelte';
	import type { ApprovalPayload, QuestionPayload, SecretPayload } from '#lib/api/inputs.ts';
	import type { InputRequestPayload } from '#lib/api/threads.ts';
	import InputRequestCard from '#lib/components/inputs/input-request-card.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import type { ChatItem } from './chat-items.ts';
	import AssistantMessage from './assistant-message.svelte';
	import EntryNote from './entry-note.svelte';
	import GuestMessage from './guest-message.svelte';
	import GuestTurnCard from './guest-turn-card.svelte';
	import MentionContext from './mention-context.svelte';
	import ToolCallCard from './tool-call-card.svelte';
	import ToolGroup from './tool-group.svelte';
	import ExternalGroup from './external-group.svelte';
	import UserMessage from './user-message.svelte';

	// Sticks to the bottom while content grows unless the user scrolled up (spec 19 §6.3).
	// Scrolls vertically only: long words wrap (inherited by every message), and wide blocks such as code and tables
	// scroll inside their own box.

	let {
		items,
		hasOlder,
		loadingOlder,
		onloadolder,
		top,
		bottom,
		stick = $bindable(true),
		threadId = null,
		agentId = null
	}: {
		items: ChatItem[];
		hasOlder: boolean;
		loadingOlder: boolean;
		onloadolder: () => Promise<void>;
		/** Pinned above the messages (the plan). */
		top?: Snippet;
		/** After the last message (the run status line). */
		bottom?: Snippet;
		/** Follows new content; set to true to jump back to the latest message. */
		stick?: boolean;
		/** The thread and its agent: answered secret cards offer "Forget" (spec 30 §7). */
		threadId?: string | null;
		agentId?: string | null;
	} = $props();

	let viewport = $state<HTMLElement>();
	let content = $state<HTMLElement>();

	function scrollToLatest(smooth = false): void {
		stick = true;
		viewport?.scrollTo({ top: viewport.scrollHeight, behavior: smooth ? 'smooth' : 'instant' });
	}

	$effect(() => {
		if (stick) scrollToLatest();
	});

	$effect(() => {
		if (!content) return;
		const observer = new ResizeObserver(() => {
			if (stick && viewport) viewport.scrollTop = viewport.scrollHeight;
		});
		observer.observe(content);
		return () => observer.disconnect();
	});

	async function onscroll() {
		if (!viewport) return;
		const fromBottom = viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight;
		stick = fromBottom < 48;
		if (viewport.scrollTop < 200 && hasOlder && !loadingOlder) {
			const before = viewport.scrollHeight;
			await onloadolder();
			await tick();
			// Keep the messages in view where they were.
			viewport.scrollTop += viewport.scrollHeight - before;
		}
	}
</script>

<div class="relative min-h-0 flex-1">
	<div
		bind:this={viewport}
		class="relative h-full overflow-x-hidden overflow-y-auto overscroll-contain wrap-break-word"
		{onscroll}
		data-testid="message-list"
	>
		{#if top}
			<div class="sticky top-0 z-10 mx-auto max-w-(--chat-width) px-4 pt-3">{@render top()}</div>
		{/if}
		<div bind:this={content} class="mx-auto flex max-w-(--chat-width) flex-col gap-4 px-4 py-6">
			{#if loadingOlder}
				<div class="flex justify-center text-muted-foreground">
					<LoaderCircle class="size-4 animate-spin" />
				</div>
			{/if}
			{#each items as item (item.key)}
				{#if item.kind === 'user'}
					<UserMessage entry={item.entry} />
				{:else if item.kind === 'assistant'}
					<AssistantMessage entry={item.entry} payload={item.payload} citations={item.citations} />
				{:else if item.kind === 'tool'}
					<ToolCallCard call={item.call} />
				{:else if item.kind === 'tool-group'}
					<ToolGroup calls={item.calls} />
				{:else if item.kind === 'external-group'}
					<ExternalGroup entries={item.entries} />
				{:else if item.kind === 'input'}
					{@const request = item.entry.payload as InputRequestPayload}
					<InputRequestCard
						id={request.inputRequestId}
						payload={request.request as QuestionPayload | ApprovalPayload | SecretPayload}
						resolution={item.response}
						{agentId}
						{threadId}
					/>
				{:else if item.kind === 'guest-turn'}
					<GuestTurnCard payload={item.payload} />
				{:else if item.kind === 'guest-message'}
					<GuestMessage payload={item.payload} turn={item.turn} entryId={item.entry.id} />
				{:else if item.kind === 'mention-context'}
					<MentionContext payload={item.payload} />
				{:else}
					<EntryNote kind={item.kind} entry={item.entry} />
				{/if}
			{/each}
			{@render bottom?.()}
		</div>
	</div>
	{#if !stick}
		<div class="pointer-events-none absolute inset-x-0 bottom-3 flex justify-center">
			<Button
				variant="outline"
				size="sm"
				class="pointer-events-auto rounded-full shadow-md"
				onclick={() => scrollToLatest(true)}
			>
				<ArrowDown />{t('chat.jumpToLatest')}
			</Button>
		</div>
	{/if}
</div>

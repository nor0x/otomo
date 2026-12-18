<script lang="ts">
	import { SendHorizontal } from '@lucide/svelte';
	import { useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { goto } from '$app/navigation';
	import { ApiError } from '#lib/api/errors.ts';
	import { submitNewThread } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import type { LiveAgent } from '#lib/components/overview/live-agents.svelte.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { newRequestId } from '#lib/utils.ts';
	import WidgetSection from './widget-section.svelte';

	// A composer on the dashboard (spec 20 §4.1): sending starts a new thread on the agent through the thread submission
	// API (spec 06) and opens it.

	let {
		title,
		agentId,
		placeholder,
		agents
	}: { title?: string; agentId: string; placeholder?: string; agents: LiveAgent[] } = $props();

	const queryClient = useQueryClient();
	const agent = $derived(agents.find((a) => a.id === agentId));
	let text = $state('');
	let sending = $state(false);

	async function send() {
		const message = text.trim();
		if (!message || sending || !agent) return;
		sending = true;
		try {
			const created = await submitNewThread(agentId, {
				requestId: newRequestId(),
				text: message,
				attachments: []
			});
			text = '';
			void queryClient.invalidateQueries({ queryKey: ['threads', agentId] });
			await goto(`/agents/${agentId}/threads/${created.threadId}`);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.sendFailed'));
		} finally {
			sending = false;
		}
	}

	function onkeydown(event: KeyboardEvent) {
		if (event.key !== 'Enter' || event.isComposing) return;
		const sends = preferences.chat.enterToSend ? !event.shiftKey : event.ctrlKey || event.metaKey;
		if (!sends) return;
		event.preventDefault();
		void send();
	}
</script>

<WidgetSection title={title || agent?.name || t('layout.widget.quickPrompt')}>
	<Card class="flex flex-1 flex-col gap-2 p-3" data-testid="quick-prompt-widget">
		{#if agent}
			<form
				class="flex items-end gap-2"
				onsubmit={(event) => {
					event.preventDefault();
					void send();
				}}
			>
				<AgentAvatar seed={agent.appearance.avatarSeed} agentId={agent.id} size={28} />
				<textarea
					bind:value={text}
					{onkeydown}
					rows="2"
					class="min-h-10 flex-1 resize-none rounded-md border bg-background px-3 py-2 text-sm outline-none focus-visible:ring-2 focus-visible:ring-ring"
					placeholder={placeholder || t('layout.quickPrompt.placeholder', { name: agent.name })}
					aria-label={t('layout.quickPrompt.label', { name: agent.name })}
					data-testid="quick-prompt-input"></textarea>
				<Button
					type="submit"
					size="icon"
					disabled={!text.trim() || sending}
					aria-label={t('chat.composer.send')}
					title={t('chat.composer.send')}
					data-testid="quick-prompt-send"
				>
					<SendHorizontal />
				</Button>
			</form>
		{:else}
			<p class="text-sm text-muted-foreground">{t('layout.quickPrompt.noAgent')}</p>
		{/if}
	</Card>
</WidgetSection>

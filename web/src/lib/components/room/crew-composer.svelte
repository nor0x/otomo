<script lang="ts">
	import { ChevronDown, SendHorizontal } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { goto } from '$app/navigation';
	import { useQueryClient } from '@tanstack/svelte-query';
	import type { AgentSummary } from '#lib/api/agents.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { submitNewThread } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import { lastAgent, rememberLastAgent } from '#lib/state/last-agent.ts';
	import { t } from '#lib/i18n/t.ts';
	import { newRequestId } from '#lib/utils.ts';

	// The crew composer (spec 23 §7.2): "To:" defaults to the agent the user talked to last; Send starts a new thread
	// with it and opens it. Mentions that pick the host and its guests come with AF-15.

	let { agents }: { agents: AgentSummary[] } = $props();

	const queryClient = useQueryClient();
	let chosen = $state<string | null>(null);
	let text = $state('');
	let sending = $state(false);

	/** The chosen agent, else the one talked to last, else the most recently active one. */
	const to = $derived.by(() => {
		const byId = (id: string | null) => (id ? agents.find((a) => a.id === id) : undefined);
		const latest = [...agents].sort((a, b) =>
			(b.lastActivityAt ?? '').localeCompare(a.lastActivityAt ?? '')
		)[0];
		return byId(chosen) ?? byId(lastAgent()) ?? latest ?? null;
	});

	async function send() {
		const message = text.trim();
		if (!to || !message || sending) return;
		sending = true;
		try {
			const created = await submitNewThread(to.id, {
				requestId: newRequestId(),
				text: message,
				attachments: []
			});
			agentLife.messageSent(to.id);
			rememberLastAgent(to.id);
			text = '';
			void queryClient.invalidateQueries({ queryKey: ['threads', to.id] });
			await goto(`/agents/${to.id}/threads/${created.threadId}`);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.sendFailed'));
		} finally {
			sending = false;
		}
	}

	function onkeydown(event: KeyboardEvent) {
		if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
			event.preventDefault();
			void send();
		}
	}
</script>

{#if to}
	<form
		class="flex flex-col gap-2 rounded-xl border bg-surface p-2 shadow-xs focus-within:ring-2 focus-within:ring-ring/40"
		data-testid="crew-composer"
		onsubmit={(event) => {
			event.preventDefault();
			void send();
		}}
	>
		<div class="flex items-center gap-2 px-1 text-sm">
			<span class="text-muted-foreground">{t('room.to')}</span>
			<Menu
				align="start"
				items={agents.map((agent) => ({
					label: agent.name,
					onselect: () => (chosen = agent.id)
				}))}
			>
				{#snippet trigger({ props })}
					<button
						{...props}
						type="button"
						class="flex items-center gap-1.5 rounded-full border px-2 py-0.5 hover:bg-muted"
						aria-label={t('room.toAgent', { name: to.name })}
						data-testid="crew-to"
						data-agent={to.id}
					>
						<AgentAvatar seed={to.appearance.avatarSeed} agentId={to.id} size={20} mode="static" />
						<span class="max-w-40 truncate">{to.name}</span>
						<ChevronDown class="size-3.5 text-muted-foreground" />
					</button>
				{/snippet}
			</Menu>
		</div>
		<div class="flex items-end gap-2">
			<textarea
				bind:value={text}
				{onkeydown}
				rows="2"
				class="min-h-12 flex-1 resize-none bg-transparent px-2 py-1 text-sm outline-none placeholder:text-muted-foreground"
				placeholder={t('room.composerPlaceholder', { name: to.name })}
				aria-label={t('room.composerLabel')}
				data-testid="crew-text"></textarea>
			<Button
				type="submit"
				size="icon"
				disabled={sending || !text.trim()}
				aria-label={t('room.send')}
				data-testid="crew-send"
			>
				<SendHorizontal />
			</Button>
		</div>
	</form>
{/if}

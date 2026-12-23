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
	import { sendsOnKey } from '#lib/components/chat/send-key.ts';
	import { lastAgent, rememberLastAgent } from '#lib/state/last-agent.ts';
	import { parseMentions } from '#lib/mentions/mentions.ts';
	import { t } from '#lib/i18n/t.ts';
	import { newRequestId } from '#lib/utils.ts';

	// The crew composer (spec 23 §7.2): "To:" defaults to the agent the user talked to last; Send starts a new thread
	// with it and opens it. A mention in the text decides instead: the first valid one is the host of the new thread, the
	// others its guests (the server reads them from the text, §6.4).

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
	/** The first mention of an agent that can host (listed, so enabled and not archived). */
	const mentioned = $derived.by(() => {
		for (const mention of parseMentions(text)) {
			const agent = agents.find((a) => a.slug.toLowerCase() === mention.slug && !a.archivedAt);
			if (agent) return agent;
		}
		return null;
	});
	const host = $derived(mentioned ?? to);

	async function send() {
		const message = text.trim();
		const target = host;
		if (!target || !message || sending) return;
		sending = true;
		try {
			const created = await submitNewThread(target.id, {
				requestId: newRequestId(),
				text: message,
				attachments: [],
				parseMentions: true
			});
			agentLife.messageSent(target.id);
			rememberLastAgent(target.id);
			text = '';
			void queryClient.invalidateQueries({ queryKey: ['threads', target.id] });
			await goto(`/agents/${target.id}/threads/${created.threadId}`);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.sendFailed'));
		} finally {
			sending = false;
		}
	}

	function onkeydown(event: KeyboardEvent) {
		if (sendsOnKey(event, true)) {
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
					key: agent.id,
					label: agent.name,
					onselect: () => (chosen = agent.id)
				}))}
			>
				{#snippet trigger({ props })}
					<button
						{...props}
						type="button"
						class="flex items-center gap-1.5 rounded-full border px-2 py-0.5 hover:bg-muted"
						aria-label={t('room.toAgent', { name: host.name })}
						data-testid="crew-to"
						data-agent={host.id}
					>
						<AgentAvatar
							seed={host.appearance.avatarSeed}
							agentId={host.id}
							size={20}
							mode="static"
						/>
						<span class="max-w-40 truncate">{host.name}</span>
						<ChevronDown class="size-3.5 text-muted-foreground" />
					</button>
				{/snippet}
			</Menu>
			{#if mentioned}
				<span
					id="crew-host-hint"
					class="truncate text-xs text-muted-foreground"
					data-testid="crew-host-hint"
				>
					{t('room.hostFromMention', { name: mentioned.name })}
				</span>
			{/if}
		</div>
		<div class="flex items-end gap-2">
			<textarea
				bind:value={text}
				{onkeydown}
				rows="2"
				class="min-h-12 flex-1 resize-none bg-transparent px-2 py-1 text-sm outline-none placeholder:text-muted-foreground"
				placeholder={t('room.composerPlaceholder', { name: to.name })}
				aria-describedby={mentioned ? 'crew-host-hint' : undefined}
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

<script lang="ts">
	import { ArrowUpRight, CornerDownRight, FileText } from '@lucide/svelte';
	import type { GuestMessagePayload, GuestTurnPayload } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import { agentById } from '#lib/mentions/directory.svelte.ts';
	import { messageStateKey } from '#lib/openui/state.ts';
	import { t } from '#lib/i18n/t.ts';

	// A guest's answer in the host thread (spec 23 §7.6): its avatar, name and @slug with a border in its color. A turn
	// that failed or was cancelled shows why, with a link to the guest's thread. The ended turn is a one-line link above.

	let {
		payload,
		turn,
		entryId
	}: { payload: GuestMessagePayload; turn: GuestTurnPayload | null; entryId?: string } = $props();

	// A guest's openui blocks render as UIs, as the host's do (spec 27 §6.1).
	const openui = $derived({
		stateKey: (index: number) => (entryId ? messageStateKey(entryId, index) : null)
	});

	const guest = $derived(agentById(payload.guestAgentId));
	const name = $derived(guest?.name ?? t('chat.guest.unknown'));
	const threadHref = $derived(
		payload.guestThreadId && payload.guestThreadId !== '00000000-0000-0000-0000-000000000000'
			? `/agents/${payload.guestAgentId}/threads/${payload.guestThreadId}`
			: null
	);
</script>

<div
	class="flex flex-col gap-1"
	data-testid="guest-message"
	data-status={payload.status}
	data-agent={payload.guestAgentId}
>
	{#if turn && threadHref}
		<a
			href={threadHref}
			class="ml-10 flex w-fit items-center gap-1 text-xs text-muted-foreground hover:text-foreground hover:underline"
			data-testid="guest-turn-done"
		>
			<CornerDownRight class="size-3.5" />
			{t('chat.guest.worked', { agent: name })}
		</a>
	{/if}
	<div class="flex items-start gap-3">
		<AgentAvatar
			seed={guest?.seed}
			agentId={payload.guestAgentId}
			size={28}
			mode="static"
			class="mt-0.5 shrink-0"
		/>
		<div
			class="min-w-0 flex-1 border-l-2 pl-3"
			style:border-color={guest?.color ?? 'var(--color-border)'}
		>
			<p class="flex flex-wrap items-baseline gap-x-2 text-sm">
				<span class="font-medium">{name}</span>
				{#if guest}<span class="text-xs text-muted-foreground">@{guest.slug}</span>{/if}
			</p>
			{#if payload.status === 'Completed'}
				{#if payload.text}
					<Markdown source={payload.text} {openui} images={payload.images} />
				{/if}
				{#if payload.truncated}
					<p class="text-xs text-muted-foreground">{t('chat.guest.truncated')}</p>
				{/if}
				{#if payload.artifacts.length}
					<ul class="mt-1 flex flex-wrap gap-2">
						{#each payload.artifacts as artifact (artifact.artifactVersionId)}
							<li>
								<a
									href="/artifacts/{artifact.artifactId}"
									class="inline-flex items-center gap-1.5 rounded-md border bg-surface px-2 py-1 text-xs wrap-anywhere hover:bg-muted"
								>
									<FileText class="size-3.5 shrink-0" />{artifact.title}
								</a>
							</li>
						{/each}
					</ul>
				{/if}
			{:else}
				<p class="text-sm text-muted-foreground" data-testid="guest-message-error">
					{payload.status === 'Cancelled'
						? t('chat.guest.cancelled', { agent: name })
						: t('chat.guest.failed', { agent: name, error: payload.error?.message ?? '' })}
				</p>
				{#if threadHref}
					<a
						href={threadHref}
						class="inline-flex items-center gap-1 text-xs font-medium hover:underline"
					>
						{t('chat.guest.openThread', { agent: name })}<ArrowUpRight class="size-3.5" />
					</a>
				{/if}
			{/if}
		</div>
	</div>
</div>

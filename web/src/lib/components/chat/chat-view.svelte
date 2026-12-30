<script lang="ts">
	import { onMount } from 'svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import { CornerLeftUp, MessageSquare, Upload, UserPlus, Users } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import type { Schemas } from '#lib/api/client.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		stopThread,
		submitNewThread,
		submitToThread,
		updateThread,
		type InputRequestPayload,
		type SubmissionMode
	} from '#lib/api/threads.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import {
		useAgentSpaceBar,
		wideQuery
	} from '#lib/components/agent-space/agent-space-bar.svelte.ts';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import { rememberLastAgent } from '#lib/state/last-agent.ts';
	import { setMentionDirectory } from '#lib/mentions/directory.svelte.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { listArtifacts } from '#lib/api/artifacts.ts';
	import {
		listSlashCommands,
		slashCommandEvent,
		slashCommandQueryKeys
	} from '#lib/api/slash-commands.ts';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { messageDraft } from '#lib/state/message-drafts.svelte.ts';
	import { ThreadStore } from '#lib/state/thread.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { newRequestId } from '#lib/utils.ts';
	import { AttachmentQueue } from './attachments.svelte.ts';
	import { buildItems } from './chat-items.ts';
	import type { SlashCommand } from './composer-menu.ts';
	import AgentGreeting from './agent-greeting.svelte';
	import AccountLimitNotice from '#lib/components/cli-accounts/account-limit-notice.svelte';
	import ChatGuests from './chat-guests.svelte';
	import ChatHeader from './chat-header.svelte';
	import Composer from './composer.svelte';
	import { takeComposeDraft } from '#lib/home/intents.ts';
	import ExternalLinkDialog from '#lib/components/home-surface/external-link-dialog.svelte';
	import { setChatActions, type UiActionBody } from '#lib/openui/chat-actions.ts';
	import { saveUiBlockAsArtifact } from '#lib/api/openui.ts';
	import MessageList from './message-list.svelte';
	import PlanChecklist from './plan-checklist.svelte';
	import RunStatusLine from './run-status-line.svelte';
	import ThreadActions from './thread-actions.svelte';
	import ThreadTitle from './thread-title.svelte';

	// One chat (spec 19 §6.3): an existing thread, or a new one that is created with the first message.

	type AgentInfo = {
		id: string;
		name: string;
		appearance: Schemas['AgentAppearance'];
		status: Schemas['AgentStatus'];
		harnessKind?: Schemas['HarnessKind'];
	};

	let {
		agentId,
		threadId,
		agent,
		modelId = null
	}: {
		agentId: string;
		threadId: string | null;
		agent: AgentInfo | null;
		/** The agent's primary model, for the header badge; null = workspace default. */
		modelId?: string | null;
	} = $props();

	const hub = useHub();
	// The page keys this view by thread, so the store lives as long as the view.
	// svelte-ignore state_referenced_locally
	const store = threadId ? new ThreadStore(threadId, hub) : null;
	// Unsent text stays with its thread (or the agent's new chat) when the user navigates away.
	// svelte-ignore state_referenced_locally
	const draft = messageDraft(agentId, threadId);

	let liveStatus = $state<Schemas['AgentStatus'] | null>(null);
	let announcement = $state('');
	let urgentAnnouncement = $state('');
	let stick = $state(true);
	/** `/plan` shows the plan also when no run is active. */
	let planPinned = $state(false);
	let dragDepth = $state(0);
	let renaming = $state(false);

	const queryClient = useQueryClient();

	// On phones the agent space's header row carries the thread title and the actions instead of the chat header.
	const bar = useAgentSpaceBar();
	const wide = new MediaQuery(wideQuery);
	$effect(() => bar?.claim({ subtitle: barSubtitle, actions: barActions }));
	const title = $derived(store?.thread?.title ?? (store ? '' : t('chat.newThread')));
	const oninvite = $derived(
		agent?.harnessKind === 'ExternalCli' ? undefined : () => void composer?.insertMention()
	);

	const attachments = new AttachmentQueue();
	const agentsQuery = createQuery(() => ({
		queryKey: queryKeys.agents(false),
		queryFn: () => listAgents(false)
	}));

	// The user's own slash commands for this agent's chats (spec 20 §6.3), refreshed when one changes.
	const commandsQuery = createQuery(() => ({
		queryKey: slashCommandQueryKeys.list(agentId),
		queryFn: () => listSlashCommands(agentId)
	}));
	const userCommands = $derived((commandsQuery.data ?? []).filter((c) => c.enabled));

	const items = $derived(store ? buildItems(store.entries, store.toolCalls) : []);
	// The agent's face (spec 23 §6.2): its listed state, the live agent.status over it, talking while text streams.
	const summary = $derived(agentsQuery.data?.find((a) => a.id === agentId));
	const expression = $derived(
		agentLife.expressionOf(
			summary ?? { id: agentId, status: liveStatus ?? agent?.status ?? 'Idle' },
			{ streaming: store?.streaming ?? false }
		)
	);
	const running = $derived(!!store?.activeRun);

	// Mentions (spec 23 §7.6): chips resolve slugs from the agent list; guests with a turn still open are busy.
	$effect(() => {
		if (agentsQuery.data) setMentionDirectory(agentsQuery.data);
	});
	const openTurns = $derived(items.flatMap((i) => (i.kind === 'guest-turn' ? [i.payload] : [])));
	const busyGuests = $derived(new Set(openTurns.map((turn) => turn.guestAgentId)));
	const replyTo = $derived.by(() => {
		const last = items.findLast((i) => i.kind === 'user' || i.kind === 'guest-message');
		if (last?.kind !== 'guest-message' || last.payload.status !== 'Completed') return null;
		const guest = agentsQuery.data?.find((a) => a.id === last.payload.guestAgentId);
		return guest ? { slug: guest.slug, name: guest.name } : null;
	});
	let composer = $state<{
		insertMention: (slug?: string) => Promise<void>;
		prefill: (text: string) => Promise<void>;
		focus: () => Promise<void>;
	}>();

	// Clicks in the agent's UIs (spec 27 §6.3): `@ToAssistant` sends a message that waits for an active run, the others go
	// through the same dialogs and toasts as a home design's intents (spec 26 §6.6).
	let externalUrl = $state<string | null>(null);
	setChatActions({
		agentId: () => agentId,
		send: sendUiAction,
		compose: (text) => void composer?.prefill(text),
		openUrl: (url) => (externalUrl = url),
		copy: (text) =>
			toast(t('openui.copyTitle'), {
				description: text.length > 120 ? `${text.slice(0, 120)}…` : text,
				action: {
					label: t('home.intent.copy'),
					onClick: () => void navigator.clipboard.writeText(text)
				}
			}),
		goto: (path) => void goto(path),
		refuse: (reason) => console.warn(`[openui] action refused: ${reason}`),
		save: (seq, index) => void saveUiBlock(seq, index)
	});

	async function saveUiBlock(seq: number, index: number) {
		if (!store) return;
		const thread = store.threadId;
		try {
			const artifact = await saveUiBlockAsArtifact(thread, seq, index);
			toast.success(t('openui.saved'), {
				action: {
					label: t('openui.open'),
					onClick: () => shell.openArtifacts(thread, artifact.id)
				}
			});
			shell.openArtifacts(thread, artifact.id);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('openui.saveFailed'));
		}
	}

	async function sendUiAction(text: string, uiAction: UiActionBody): Promise<boolean> {
		if (!store) return false;
		try {
			await submitToThread(store.threadId, {
				requestId: newRequestId(),
				text,
				attachments: [],
				mode: 'Queue',
				uiAction
			});
			agentLife.messageSent(agentId);
			stick = true;
			return true;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.sendFailed'));
			return false;
		}
	}

	onMount(() => {
		void store?.start();
		// A home design's `compose` intent left text for this agent's new thread (spec 26 §6.6).
		// …or an artifact UI's `@ToAssistant` in a home widget, for this thread (spec 27 §6.3).
		const composed = takeComposeDraft(agentId, threadId);
		if (composed) {
			draft.compose(composed);
			void composer?.focus();
		}
		// Chat preference (spec 20): on wide screens, a chat with artifacts opens with the artifacts panel.
		if (
			store &&
			preferences.chat.rightPanelDefault === 'artifacts' &&
			window.matchMedia('(min-width: 1024px)').matches
		) {
			const id = store.threadId;
			listArtifacts({ threadId: id }, undefined, 1)
				.then((page) => {
					if (page.items.length > 0 && !shell.rightPanelOpen) shell.openArtifacts(id);
				})
				.catch(() => {});
		}
		// Presence (spec 15 §6.5): no external notification for the thread on screen; a hidden tab is not viewing it.
		const present = () =>
			hub.setPresence(store && document.visibilityState === 'visible' ? store.threadId : null);
		present();
		document.addEventListener('visibilitychange', present);
		const offStatus = hub.on<{ agentId: string; status: Schemas['AgentStatus'] }>(
			'agent.status',
			(event) => {
				if (event.data.agentId === agentId) liveStatus = event.data.status;
			}
		);
		const offCommands = hub.on(
			slashCommandEvent,
			() => void queryClient.invalidateQueries({ queryKey: slashCommandQueryKeys.all })
		);
		return () => {
			offStatus();
			offCommands();
			document.removeEventListener('visibilitychange', present);
			hub.setPresence(null);
			store?.dispose();
		};
	});

	// Announce finished answers to screen readers (spec 19 §6.6).
	let sealedAnswers = -1;
	$effect(() => {
		if (!store || store.loading) return;
		const count = store.entries.filter(
			(e) => e.type === 'assistant.message' && e.state === 'Sealed'
		).length;
		if (sealedAnswers >= 0 && count > sealedAnswers)
			announcement = t('chat.announce.reply', { agent: agent?.name ?? '' });
		sealedAnswers = count;
	});

	// Announce new approval requests and questions at once (spec 19 §6.6): they stop the agent until answered.
	let knownInputs: Set<number> | null = null;
	$effect(() => {
		if (!store || store.loading) return;
		const pending = store.pendingInputs;
		const fresh = knownInputs ? pending.filter((e) => !knownInputs!.has(e.seq)) : [];
		knownInputs = new Set(pending.map((e) => e.seq));
		const latest = fresh.at(-1);
		if (!latest) return;
		const kind = (latest.payload as InputRequestPayload).kind;
		urgentAnnouncement = t(
			kind === 'Approval' ? 'chat.announce.approval' : 'chat.announce.question',
			{ agent: agent?.name ?? '' }
		);
	});

	async function send({
		text,
		mode,
		attachments: fileIds
	}: {
		text: string;
		mode: SubmissionMode;
		attachments: string[];
	}): Promise<boolean> {
		try {
			if (store) {
				await submitToThread(store.threadId, {
					requestId: newRequestId(),
					text,
					attachments: fileIds,
					mode: running ? mode : undefined,
					parseMentions: true
				});
				agentLife.messageSent(agentId);
				stick = true;
			} else {
				const created = await submitNewThread(agentId, {
					requestId: newRequestId(),
					text,
					attachments: fileIds,
					parseMentions: true
				});
				void queryClient.invalidateQueries({ queryKey: ['threads', agentId] });
				await goto(`/agents/${agentId}/threads/${created.threadId}`, { replaceState: true });
			}
			rememberLastAgent(agentId);
			return true;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.sendFailed'));
			return false;
		}
	}

	function command(cmd: SlashCommand) {
		switch (cmd.name) {
			case 'new':
				void goto(`/agents/${agentId}/threads/new`);
				break;
			case 'stop':
				if (store?.activeRun || openTurns.length) void stop();
				else toast.info(t('chat.command.nothingToStop'));
				break;
			case 'plan':
				if (store?.plan?.items.length) planPinned = !planPinned;
				else toast.info(t('chat.command.noPlan'));
				break;
			case 'settings':
				void goto(`/agents/${agentId}/settings`);
				break;
			case 'terminal':
			case 'files':
				shell.openSandbox(agentId, cmd.name);
				break;
			case 'artifacts':
				shell.openArtifacts(store?.threadId ?? null);
				break;
			case 'trace':
				shell.openTrace(agentId, store?.threadId ?? null);
				break;
		}
	}

	async function rename(title: string): Promise<boolean> {
		const thread = store?.thread;
		if (!thread) return false;
		try {
			// Last writer wins: threads have no ETag (spec 06 §9.1).
			const updated = await updateThread(thread.id, { title });
			thread.title = updated.title;
			void queryClient.invalidateQueries({ queryKey: ['threads', agentId] });
			return true;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
			return false;
		}
	}

	const hasFiles = (event: DragEvent) => event.dataTransfer?.types.includes('Files') ?? false;

	/** Stops the host's run and the thread's guest turns (spec 23 §6.5). */
	async function stop() {
		if (!store || (!store.activeRun && !openTurns.length)) return;
		try {
			await stopThread(store.threadId);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.stopFailed'));
		}
	}
</script>

<svelte:head><title>{title ? `${title} · ` : ''}{agent?.name ?? ''} · otomo</title></svelte:head>

{#snippet titleSlot()}
	<ThreadTitle title={store?.thread?.title ?? ''} bind:editing={renaming} onsave={rename} />
{/snippet}
{#snippet actions()}
	<ThreadActions
		{agentId}
		agentName={agent?.name ?? ''}
		externalCli={agent?.harnessKind === 'ExternalCli'}
		{modelId}
		{store}
		onrename={() => (renaming = true)}
	/>
{/snippet}

{#snippet barSubtitle()}
	{#if store?.thread}
		{@render titleSlot()}
	{:else if title}
		<span class="truncate text-xs text-muted-foreground" data-testid="thread-title">{title}</span>
	{/if}
{/snippet}

{#snippet barActions()}
	{#if store?.thread?.guests?.length}
		<ChatGuests guests={store.thread.guests} />
	{/if}
	{#if oninvite}
		<button
			type="button"
			class="shrink-0 rounded-md p-1.5 text-muted-foreground hover:bg-muted hover:text-foreground"
			aria-label={t('chat.guests.invite')}
			title={t('chat.guests.invite')}
			data-testid="chat-invite"
			onclick={oninvite}
		>
			<UserPlus class="size-4" />
		</button>
	{/if}
	{@render actions()}
{/snippet}

<div
	class="relative flex h-full min-h-0 flex-col"
	data-testid="chat"
	role="region"
	aria-label={t('chat.region')}
	ondragenter={(event) => {
		if (hasFiles(event)) dragDepth++;
	}}
	ondragleave={(event) => {
		if (hasFiles(event)) dragDepth = Math.max(0, dragDepth - 1);
	}}
	ondragover={(event) => {
		if (hasFiles(event)) event.preventDefault();
	}}
	ondrop={(event) => {
		if (!hasFiles(event)) return;
		event.preventDefault();
		dragDepth = 0;
		attachments.add(Array.from(event.dataTransfer?.files ?? []));
	}}
>
	{#if dragDepth > 0}
		<div
			class="pointer-events-none absolute inset-2 z-30 flex flex-col items-center justify-center gap-2 rounded-xl border-2 border-dashed border-primary bg-background/80 text-sm font-medium"
			data-testid="drop-overlay"
		>
			<Upload class="size-6 text-primary" />
			{t('chat.attachments.drop')}
		</div>
	{/if}
	{#if !bar || wide.current}
		<ChatHeader
			{agent}
			{expression}
			reaction={agentLife.reactions.get(agentId) ?? null}
			status={liveStatus ?? agent?.status ?? null}
			{title}
			titleSlot={store?.thread ? titleSlot : undefined}
			guests={store?.thread?.guests ?? []}
			{oninvite}
			{actions}
		/>
	{/if}
	{#if store?.thread?.parent}
		{@const parent = store.thread.parent}
		<nav
			aria-label={t('chat.breadcrumb.label')}
			class="flex min-w-0 items-center gap-1.5 border-b bg-muted/30 px-3 py-1.5 text-xs text-muted-foreground sm:px-4"
			data-testid="thread-breadcrumb"
		>
			{#if parent.origin === 'Mention'}
				<Users class="size-3.5 shrink-0" />
				<span class="shrink-0">{t('chat.breadcrumb.with')}</span>
			{:else}
				<CornerLeftUp class="size-3.5 shrink-0" />
				<span class="shrink-0">{t('chat.breadcrumb.from')}</span>
			{/if}
			<a
				href="/agents/{parent.agentId}/threads/{parent.threadId}"
				class="min-w-0 truncate font-medium text-foreground hover:underline"
			>
				{parent.agentName} · {parent.title || t('inbox.untitled')}
			</a>
		</nav>
	{/if}

	{#if store?.error}
		<EmptyState
			icon={MessageSquare}
			title={store.error.status === 404 ? t('chat.notFound') : t('chat.loadFailed')}
			body={store.error.status === 404 ? undefined : store.error.title}
		/>
	{:else if store}
		<MessageList
			bind:stick
			{items}
			threadId={store.threadId}
			{agentId}
			hasOlder={store.hasOlder}
			loadingOlder={store.loadingOlder}
			onloadolder={() => store.loadOlder()}
		>
			{#snippet top()}
				{#if store.plan && (store.activeRun || planPinned) && store.plan.items.length}
					<PlanChecklist plan={store.plan} />
				{/if}
			{/snippet}
			{#snippet bottom()}
				{#if store.activeRun}
					<RunStatusLine run={store.activeRun} {items} entries={store.entries} />
				{/if}
			{/snippet}
		</MessageList>
	{:else}
		<div class="relative flex min-h-0 flex-1 flex-col justify-center overflow-y-auto py-6">
			{#if agent}
				<AgentGreeting
					agentId={agent.id}
					seed={agent.appearance.avatarSeed}
					name={agent.name}
					description={summary?.description}
					{expression}
					reaction={agentLife.reactions.get(agentId) ?? null}
				/>
			{/if}
		</div>
	{/if}

	{#if agent?.harnessKind === 'ExternalCli'}
		<AccountLimitNotice {agentId} />
	{/if}
	<Composer
		bind:this={composer}
		bind:text={draft.text}
		{running}
		stoppable={running || openTurns.length > 0}
		host={summary ?? null}
		busy={busyGuests}
		{replyTo}
		{attachments}
		agents={agentsQuery.data ?? []}
		commands={userCommands}
		agentName={agent?.name ?? ''}
		disabled={!!store?.error}
		onsend={send}
		onstop={stop}
		oncommand={command}
	/>
	<ExternalLinkDialog bind:url={externalUrl} />
	<div class="sr-only" aria-live="polite">{announcement}</div>
	<div class="sr-only" aria-live="assertive" aria-atomic="true">{urgentAnnouncement}</div>
</div>

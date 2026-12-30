<script lang="ts">
	import { formatDateTime } from '#lib/i18n/format.ts';
	import {
		Archive,
		ArchiveRestore,
		Download,
		FileBox,
		Globe,
		KeyRound,
		ListTree,
		Monitor,
		MoreHorizontal,
		PanelLeft,
		Pencil,
		Pin,
		PinOff,
		ScrollText,
		Settings,
		SquareTerminal,
		Terminal,
		Trash2
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import { ApiError } from '#lib/api/errors.ts';
	import { allEntries, archiveThread, deleteThread, updateThread } from '#lib/api/threads.ts';
	import { openThreadTerminal, type TerminalLaunch } from '#lib/api/external-cli.ts';
	import {
		listSessionSecrets,
		sessionSecretEvents,
		sessionSecretQueryKeys
	} from '#lib/api/session-secrets.ts';
	import { getAgent, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import CliTerminalDialog from '#lib/components/agents/cli-terminal-dialog.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Menu, { type MenuItem } from '#lib/components/ui/menu.svelte';
	import type { ThreadStore } from '#lib/state/thread.svelte.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import SessionSecretsDialog from './session-secrets-dialog.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { exportFileName, threadToMarkdown } from './export.ts';

	// Header buttons and the thread menu (spec 19 §6.3). Terminal opens the sandbox terminal beside the chat,
	// Computer the agent's computer page (spec 09), Artifacts the thread's artifacts beside the chat (spec 14), Trace
	// the trace of the thread's runs beside the chat (spec 18). The menu also has Trace (the header hides its buttons
	// on narrow screens) and the agent's logs. External CLI agents (spec 08 §6.6) also get "Open in terminal": the thread's
	// CLI session, resumed interactively in the sandbox (not mirrored into the thread).

	let {
		agentId,
		agentName,
		externalCli = false,
		modelId,
		store,
		onrename
	}: {
		agentId: string;
		agentName: string;
		externalCli?: boolean;
		modelId: string | null;
		store: ThreadStore | null;
		onrename: () => void;
	} = $props();

	const queryClient = useQueryClient();
	let deleteOpen = $state(false);
	let busy = $state(false);
	let launch = $state<TerminalLaunch | null>(null);
	let terminalOpen = $state(false);

	const thread = $derived(store?.thread ?? null);

	// The thread's session secrets (spec 30 §7): a key badge while there are any, and the Secrets dialog.
	const hub = useHub();
	let secretsOpen = $state(false);
	const sessionSecrets = createQuery(() => ({
		queryKey: sessionSecretQueryKeys.thread(thread?.id ?? ''),
		queryFn: () => listSessionSecrets(thread!.id),
		enabled: !!thread
	}));
	const secrets = $derived(sessionSecrets.data ?? []);
	// The agent's own secret variables (spec 32 §7), listed below the session secrets; the agent query is cached.
	const agentQuery = createQuery(() => ({
		queryKey: agentQueryKeys.agent(agentId),
		queryFn: () => getAgent(agentId),
		enabled: !!agentId
	}));
	const agentSecrets = $derived.by(() => {
		const sandbox = agentQuery.data?.agent.currentVersion.config.sandbox;
		return sandbox?.enabled ? Object.keys(sandbox.secretEnv ?? {}).sort() : [];
	});
	$effect(() => {
		const id = thread?.id;
		if (!id) return;
		const offs = sessionSecretEvents.map((type) =>
			hub.on<{ threadId?: string }>(type, (event) => {
				if (event.data.threadId === id)
					void queryClient.invalidateQueries({ queryKey: sessionSecretQueryKeys.thread(id) });
			})
		);
		return () => offs.forEach((off) => off());
	});

	async function act(action: () => Promise<unknown>, done?: string): Promise<boolean> {
		busy = true;
		try {
			await action();
			if (done) toast.success(done);
			await queryClient.invalidateQueries({ queryKey: ['threads', agentId] });
			return true;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
			return false;
		} finally {
			busy = false;
		}
	}

	async function togglePin() {
		if (!thread) return;
		const pinned = !thread.pinned;
		await act(
			async () => {
				const updated = await updateThread(thread.id, { pinned });
				thread.pinned = updated.pinned;
			},
			pinned ? t('chat.thread.pinned') : t('chat.thread.unpinned')
		);
	}

	async function toggleArchive() {
		if (!thread) return;
		const archive = !thread.archived;
		const ok = await act(
			() => archiveThread(thread.id, archive),
			archive ? t('chat.thread.archived') : t('chat.thread.unarchived')
		);
		if (!ok) return;
		thread.archived = archive;
		if (archive) await goto(`/agents/${agentId}`);
	}

	async function openCliTerminal() {
		if (!thread) return;
		const id = thread.id;
		await act(async () => {
			launch = await openThreadTerminal(id);
			terminalOpen = true;
		});
	}

	async function remove() {
		if (!thread) return;
		const ok = await act(() => deleteThread(thread.id), t('chat.thread.deleted'));
		deleteOpen = false;
		if (ok) await goto(`/agents/${agentId}`, { replaceState: true });
	}

	async function exportMarkdown() {
		if (!thread) return;
		try {
			const entries = await allEntries(thread.id);
			const title = thread.title || t('chat.newThread');
			const markdown = threadToMarkdown(title, agentName, entries, {
				you: t('chat.export.you'),
				exported: t('chat.export.exported', {
					agent: agentName,
					date: formatDateTime(new Date())
				}),
				tool: t('chat.export.tool'),
				error: t('chat.export.error'),
				summary: t('chat.compaction.title')
			});
			// A download link; native apps get a save dialog with spec 21.
			const url = URL.createObjectURL(new Blob([markdown], { type: 'text/markdown' }));
			const link = document.createElement('a');
			link.href = url;
			link.download = exportFileName(title);
			link.click();
			setTimeout(() => URL.revokeObjectURL(url), 1000);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.export.failed'));
		}
	}

	const items = $derived<MenuItem[]>(
		thread
			? [
					{
						label: thread.pinned ? t('chat.thread.unpin') : t('chat.thread.pin'),
						icon: thread.pinned ? PinOff : Pin,
						onselect: () => void togglePin()
					},
					{ label: t('chat.thread.rename'), icon: Pencil, onselect: onrename },
					{ label: t('chat.secrets.menu'), icon: KeyRound, onselect: () => (secretsOpen = true) },
					...(externalCli
						? [
								{
									label: t('chat.header.cliTerminal'),
									icon: Terminal,
									onselect: () => void openCliTerminal()
								}
							]
						: []),
					{
						label: t('chat.header.trace'),
						icon: ListTree,
						onselect: () => shell.openTrace(agentId, thread?.id ?? null)
					},
					{
						label: t('chat.thread.logs'),
						icon: ScrollText,
						onselect: () => void goto(`/agents/${agentId}/activity/logs`)
					},
					{
						label: t('chat.thread.export'),
						icon: Download,
						onselect: () => void exportMarkdown()
					},
					{
						label: thread.archived ? t('chat.thread.unarchive') : t('chat.thread.archive'),
						icon: thread.archived ? ArchiveRestore : Archive,
						onselect: () => void toggleArchive()
					},
					{
						label: t('chat.thread.delete'),
						icon: Trash2,
						destructive: true,
						onselect: () => (deleteOpen = true)
					}
				]
			: []
	);
</script>

<div class="flex shrink-0 items-center gap-1">
	{#if secrets.length}
		<button
			type="button"
			class="inline-flex items-center gap-1 rounded-full border border-status-waiting/40 px-2 py-0.5 text-xs text-status-waiting hover:bg-muted"
			title={t('chat.secrets.badge')}
			aria-label={t('chat.secrets.badge')}
			onclick={() => (secretsOpen = true)}
			data-testid="session-secrets-badge"
		>
			<KeyRound class="size-3" />{secrets.length}
		</button>
	{/if}
	{#if modelId}
		<span
			class="hidden max-w-40 truncate rounded-full border px-2 py-0.5 font-mono text-xs text-muted-foreground md:inline"
			title={t('chat.header.model')}
			data-testid="model-badge"
		>
			{modelId}
		</span>
	{/if}
	<Button
		variant="ghost"
		size="icon"
		class="lg:hidden"
		aria-label={t('chat.threads.title')}
		onclick={() => (shell.threadListOpen = true)}
	>
		<PanelLeft />
	</Button>
	<div class="hidden items-center gap-1 sm:flex">
		{#if externalCli && thread}
			<Button
				variant="ghost"
				size="icon"
				aria-label={t('chat.header.cliTerminal')}
				title={t('chat.header.cliTerminal')}
				disabled={busy}
				onclick={() => void openCliTerminal()}
				data-testid="cli-terminal-open"
			>
				<Terminal />
			</Button>
		{/if}
		<Button
			variant="ghost"
			size="icon"
			aria-label={t('chat.header.terminal')}
			title={t('chat.header.terminal')}
			onclick={() => shell.openSandbox(agentId, 'terminal')}
		>
			<SquareTerminal />
		</Button>
		<Button
			variant="ghost"
			size="icon"
			aria-label={t('chat.header.browser')}
			title={t('chat.header.browser')}
			onclick={() => shell.openSandbox(agentId, 'browser')}
		>
			<Globe />
		</Button>
		<Button
			variant="ghost"
			size="icon"
			href="/agents/{agentId}/computer"
			aria-label={t('chat.header.computer')}
			title={t('chat.header.computer')}
		>
			<Monitor />
		</Button>
		<Button
			variant="ghost"
			size="icon"
			aria-label={t('chat.header.artifacts')}
			title={t('chat.header.artifacts')}
			onclick={() => shell.openArtifacts(thread?.id ?? null)}
		>
			<FileBox />
		</Button>
		<Button
			variant="ghost"
			size="icon"
			aria-label={t('chat.header.trace')}
			title={t('chat.header.trace')}
			onclick={() => shell.openTrace(agentId, thread?.id ?? null)}
			data-testid="thread-trace"
		>
			<ListTree />
		</Button>
		<Button
			variant="ghost"
			size="icon"
			href="/agents/{agentId}/settings"
			aria-label={t('chat.header.settings')}
			title={t('chat.header.settings')}
		>
			<Settings />
		</Button>
	</div>
	{#if items.length}
		<Menu {items}>
			{#snippet trigger({ props })}
				<Button
					{...props}
					variant="ghost"
					size="icon"
					disabled={busy}
					aria-label={t('chat.thread.menu')}
				>
					<MoreHorizontal />
				</Button>
			{/snippet}
		</Menu>
	{/if}
</div>

<Dialog bind:open={deleteOpen} title={t('chat.thread.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('chat.thread.deleteTitle')}</h2>
		<p class="text-sm">{t('chat.thread.deleteBody')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" disabled={busy} onclick={remove}>
				{t('chat.thread.delete')}
			</Button>
		</div>
	</div>
</Dialog>

{#if thread}
	<SessionSecretsDialog
		bind:open={secretsOpen}
		threadId={thread.id}
		{secrets}
		{agentId}
		{agentSecrets}
	/>
{/if}

<CliTerminalDialog
	bind:open={terminalOpen}
	{launch}
	title={t('chat.cliTerminal.title')}
	notice={t('chat.cliTerminal.notice')}
/>

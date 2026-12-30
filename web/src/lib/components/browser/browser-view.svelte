<script lang="ts">
	import { Camera, Globe, Maximize2, Minimize2, Plus, X } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { onMount } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import {
		browserQueryKeys,
		browserScreenshotUrl,
		browserTabs,
		getBrowserState,
		giveControlBack,
		navigateBrowser,
		takeControl,
		type BrowserLeaseEvent
	} from '#lib/api/browser.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { latestThreadId } from '#lib/api/threads.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import TabStrip from '#lib/components/ui/tab-strip.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { messageDraft } from '#lib/state/message-drafts.svelte.ts';
	import { session } from '#lib/state/session.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import BrowserScreen from './browser-screen.svelte';
	import ScreenshotButton from './screenshot-button.svelte';

	// An agent's browser (spec 10 §7): the live view of a headful browser with the driver lease (D17), its tabs and
	// URL bar; a headless browser shows a fresh screenshot on request instead.

	let {
		agentId,
		sandboxId,
		class: className
	}: { agentId: string; sandboxId: string; class?: string } = $props();

	const hub = useHub();
	const queryClient = useQueryClient();
	const stateQuery = createQuery(() => ({
		queryKey: browserQueryKeys.state(sandboxId),
		queryFn: () => getBrowserState(sandboxId),
		// Tabs change with the agent's navigation; there is no event for that.
		refetchInterval: 5000
	}));

	let busy = $state(false);
	let fullScreen = $state(false);
	let idleNotice = $state(false);
	let address = $state('');
	let editing = $state(false);
	let screenshot = $state<string | null>(null);

	const browser = $derived(stateQuery.data ?? null);
	const lease = $derived(browser?.lease ?? null);
	const driving = $derived(lease?.driver === 'User' && lease.userId === session.me?.userId);
	const activeTab = $derived(browser?.tabs.find((tab) => tab.active) ?? browser?.tabs[0] ?? null);
	const leaseText = $derived(
		!lease || lease.driver === 'None'
			? t('browser.lease.none')
			: lease.driver === 'Agent'
				? t('browser.lease.agent')
				: driving
					? t('browser.lease.you')
					: t('browser.lease.user', { name: lease.userName ?? t('browser.lease.someone') })
	);

	$effect(() => {
		if (!editing) address = activeTab?.url ?? '';
	});

	function refresh() {
		void queryClient.invalidateQueries({ queryKey: browserQueryKeys.state(sandboxId) });
	}

	onMount(() => {
		// A lease change before the server sent the agent's events would be missed: read the state again then.
		const offTopic = hub.subscribe([`agent:${agentId}`], refresh);
		const offLease = hub.on<BrowserLeaseEvent>('browser.lease', (event) => {
			if (event.data.agentId !== agentId) return;
			if (event.data.reason === 'idle' && driving) idleNotice = true;
			if (event.data.driver === 'User') idleNotice = false;
			refresh();
		});
		const offResync = hub.onResynced(refresh);
		return () => {
			offTopic();
			offLease();
			offResync();
			if (screenshot) URL.revokeObjectURL(screenshot);
		};
	});

	async function act(action: () => Promise<unknown>) {
		busy = true;
		try {
			await action();
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		} finally {
			busy = false;
			refresh();
		}
	}

	function go(event: SubmitEvent) {
		event.preventDefault();
		const value = address.trim();
		if (!driving || !value) return;
		const url = /^[a-z][a-z0-9+.-]*:/i.test(value) ? value : `https://${value}`;
		editing = false;
		void act(() => navigateBrowser(sandboxId, url));
	}

	/** A saved screenshot is a new file: an open file list shows it. */
	function refreshFiles() {
		void queryClient.invalidateQueries({ queryKey: ['sandbox', sandboxId, 'files'] });
	}

	/** "Open in Files" of a saved screenshot: the computer's Files tab with the file selected. */
	function openInFiles(path: string) {
		fullScreen = false;
		void goto(`/agents/${agentId}/computer/files?${new URLSearchParams({ path })}`);
	}

	/**
	 * "Add to message": the path goes into the message box of the agent's current conversation — the chat beside this
	 * panel, else the agent's latest thread (a new chat when it has none). It is not sent.
	 */
	async function addToMessage(path: string) {
		const text = `\`${path}\``;
		const params = page.params as { id?: string; threadId?: string };
		const onChat = params.id === agentId && page.route.id?.includes('/agents/[id]/threads/');
		if (onChat) {
			messageDraft(agentId, params.threadId ?? null).compose(text);
			return;
		}
		let threadId: string | null = null;
		try {
			threadId = await latestThreadId(agentId);
		} catch {
			// No thread list: a new chat gets it.
		}
		messageDraft(agentId, threadId).compose(text);
		fullScreen = false;
		await goto(`/agents/${agentId}/threads/${threadId ?? 'new'}`);
	}

	async function showScreenshot() {
		busy = true;
		try {
			const url = await browserScreenshotUrl(sandboxId);
			if (screenshot) URL.revokeObjectURL(screenshot);
			screenshot = url;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		} finally {
			busy = false;
		}
	}
</script>

{#if stateQuery.isError}
	<p role="alert" class="p-4 text-sm text-destructive">
		{stateQuery.error instanceof ApiError ? stateQuery.error.title : stateQuery.error?.message}
	</p>
{:else if !browser}
	<p class="p-4 text-sm text-muted-foreground">{t('common.loading')}</p>
{:else if browser.mode === 'Off'}
	<EmptyState icon={Globe} title={t('browser.off.title')} body={t('browser.off.body')}>
		<Button variant="outline" size="sm" href="/agents/{agentId}/settings/sandbox">
			{t('browser.off.settings')}
		</Button>
	</EmptyState>
{:else if browser.available === false}
	<EmptyState
		icon={Globe}
		title={t('browser.unavailable.title')}
		body={t('browser.unavailable.body')}
	/>
{:else}
	<div
		class={cn(
			'flex min-h-0 flex-col gap-2',
			fullScreen && 'fixed inset-0 z-50 bg-background p-2',
			className
		)}
		data-testid="browser-view"
		data-mode={browser.mode}
		data-driver={lease?.driver ?? 'None'}
		data-driving={driving}
	>
		<div class="flex flex-wrap items-center gap-2">
			<span
				class={cn(
					'inline-flex items-center gap-1.5 rounded-full border px-2 py-0.5 text-xs',
					driving && 'border-primary text-primary'
				)}
				data-testid="browser-lease"
			>
				<span
					class={cn(
						'size-2 rounded-full',
						lease?.driver === 'Agent'
							? 'bg-status-running'
							: lease?.driver === 'User'
								? 'bg-primary'
								: 'bg-muted-foreground'
					)}
				></span>
				{leaseText}
			</span>
			<span class="flex-1"></span>
			{#if driving}
				<Button
					size="sm"
					variant="outline"
					disabled={busy}
					onclick={() => act(() => giveControlBack(sandboxId))}
				>
					{t('browser.giveBack')}
				</Button>
			{:else}
				<Button size="sm" disabled={busy} onclick={() => act(() => takeControl(sandboxId))}>
					{t('browser.takeControl')}
				</Button>
			{/if}
			{#if browser.mode === 'Headful'}
				<ScreenshotButton
					{sandboxId}
					disabled={!browser.running}
					onopen={openInFiles}
					oncompose={(path: string) => void addToMessage(path)}
					onsaved={refreshFiles}
				/>
				<Button
					size="icon"
					variant="ghost"
					aria-label={fullScreen ? t('browser.exitFullScreen') : t('browser.fullScreen')}
					title={fullScreen ? t('browser.exitFullScreen') : t('browser.fullScreen')}
					onclick={() => (fullScreen = !fullScreen)}
				>
					{#if fullScreen}<Minimize2 />{:else}<Maximize2 />{/if}
				</Button>
			{/if}
		</div>

		{#if idleNotice}
			<div
				class="flex items-center gap-2 rounded-md border bg-muted px-3 py-2 text-sm"
				role="status"
				data-testid="browser-idle-notice"
			>
				<span class="flex-1">{t('browser.idleNotice')}</span>
				<button
					type="button"
					class="rounded p-0.5 hover:bg-background"
					aria-label={t('common.close')}
					onclick={() => (idleNotice = false)}
				>
					<X class="size-4" />
				</button>
			</div>
		{/if}

		{#if browser.tabs.length}
			<TabStrip
				label={t('browser.tabs')}
				items={browser.tabs.map((tab) => ({
					id: tab.id,
					label: tab.title || tab.url,
					title: tab.url,
					disabled: !driving || busy,
					closeLabel:
						driving && browser.tabs.length > 1
							? t('browser.closeTab', { title: tab.title || tab.url })
							: undefined,
					closeDisabled: busy
				}))}
				active={browser.tabs.find((tab) => tab.active)?.id ?? null}
				onselect={(id: string) => act(() => browserTabs(sandboxId, 'activate', id))}
				onclose={(id: string) => act(() => browserTabs(sandboxId, 'close', id))}
				itemClass="max-w-56"
			>
				{#snippet trailing()}
					{#if driving}
						<button
							type="button"
							class="shrink-0 rounded-md border p-1 hover:bg-muted"
							aria-label={t('browser.newTab')}
							title={t('browser.newTab')}
							disabled={busy}
							onclick={() => act(() => browserTabs(sandboxId, 'new'))}
						>
							<Plus class="size-3.5" />
						</button>
					{/if}
				{/snippet}
			</TabStrip>
		{/if}

		<form class="flex gap-2" onsubmit={go}>
			<Input
				bind:value={address}
				class="font-mono text-xs"
				aria-label={t('browser.address')}
				placeholder={t('browser.addressPlaceholder')}
				readonly={!driving}
				onfocus={() => (editing = driving)}
				onblur={() => (editing = false)}
				inputmode="url"
				autocomplete="off"
				spellcheck={false}
			/>
		</form>

		{#if browser.mode === 'Headful'}
			<BrowserScreen {sandboxId} {driving} class="min-h-64 flex-1" />
			{#if !driving}
				<p class="text-xs text-muted-foreground">{t('browser.viewOnly')}</p>
			{/if}
		{:else}
			<div class="flex flex-col items-start gap-2" data-testid="browser-headless">
				<p class="text-sm text-muted-foreground">{t('browser.headless')}</p>
				<Button
					size="sm"
					variant="outline"
					disabled={busy || !browser.running}
					onclick={showScreenshot}
				>
					<Camera />{t('browser.showScreenshot')}
				</Button>
				<ScreenshotButton
					{sandboxId}
					disabled={!browser.running}
					onopen={openInFiles}
					oncompose={(path: string) => void addToMessage(path)}
					onsaved={refreshFiles}
				/>
				{#if !browser.running}
					<p class="text-xs text-muted-foreground">{t('browser.notRunning')}</p>
				{/if}
				{#if screenshot}
					<img
						src={screenshot}
						alt={t('browser.screenshotOf', { url: activeTab?.url ?? '' })}
						class="max-h-[32rem] max-w-full rounded-md border"
						data-testid="browser-screenshot"
					/>
				{/if}
			</div>
		{/if}
	</div>
{/if}

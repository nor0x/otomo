<script lang="ts">
	import { untrack } from 'svelte';
	import {
		FileJson,
		FlaskConical,
		Pencil,
		Plug,
		PlugZap,
		Plus,
		Server,
		Trash2
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import AvatarStack from '#lib/components/library/avatar-stack.svelte';
	import { usersOf } from '#lib/components/library/uses.ts';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import {
		deleteMcpServer,
		disconnectMcpOAuth,
		getMcpServer,
		listMcpServers,
		mcpQueryKeys,
		startMcpOAuth,
		testMcpServer,
		type McpServer,
		type McpTestResult
	} from '#lib/api/mcp.ts';
	import { listAgents, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import McpImportDialog from './mcp-import-dialog.svelte';
	import McpServerDialog from './mcp-server-dialog.svelte';
	import McpToolsList from './mcp-tools-list.svelte';

	// Settings → MCP servers (spec 13 §7): the list with status and tool count, add/edit, import, test, OAuth.

	const queryClient = useQueryClient();
	const servers = createQuery(() => ({ queryKey: mcpQueryKeys.all, queryFn: listMcpServers }));
	const agents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(),
		queryFn: () => listAgents()
	}));

	let editorOpen = $state(false);
	let editing = $state<{ server: McpServer; etag: string } | null>(null);
	let importOpen = $state(false);
	let deleting = $state<McpServer | null>(null);
	let deleteOpen = $state(false);
	let testing = $state<McpServer | null>(null);
	let testOpen = $state(false);
	let testAgent = $state('');
	let testResult = $state<McpTestResult | null>(null);
	let testBusy = $state(false);
	let busyId = $state<string | null>(null);

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : String(e);
	}

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: mcpQueryKeys.all });
	}

	// Back from an OAuth sign-in: ?oauth=connected&server=<id> or ?oauth=error&reason=<code>.
	$effect(() => {
		const oauth = page.url.searchParams.get('oauth');
		if (!oauth) return;
		untrack(() => {
			if (oauth === 'connected') toast.success(t('mcp.oauth.connected'));
			else
				toast.error(t('mcp.oauth.failed', { reason: page.url.searchParams.get('reason') ?? '' }));
			void refresh();
			void goto('/settings/mcp', { replaceState: true });
		});
	});

	function add() {
		editing = null;
		editorOpen = true;
	}

	async function edit(server: McpServer) {
		busyId = server.id;
		try {
			editing = await getMcpServer(server.id);
			editorOpen = true;
		} catch (e) {
			toast.error(message(e));
		} finally {
			busyId = null;
		}
	}

	async function saved(server: McpServer) {
		toast.success(t('mcp.saved', { name: server.name }));
		await refresh();
	}

	function openTest(server: McpServer) {
		testing = server;
		testResult = null;
		testOpen = true;
		if (server.transport === 'Http') void runTest();
	}

	async function runTest() {
		if (!testing) return;
		testBusy = true;
		testResult = null;
		try {
			testResult = await testMcpServer(
				testing.id,
				testing.transport === 'Stdio' ? testAgent || null : null
			);
			await refresh();
		} catch (e) {
			testResult = {
				ok: false,
				serverInfo: null,
				tools: [],
				warnings: [],
				error: message(e),
				errorCode: e instanceof ApiError ? (e.errorCode ?? null) : null
			};
		} finally {
			testBusy = false;
		}
	}

	async function connect(server: McpServer) {
		busyId = server.id;
		try {
			window.location.assign(await startMcpOAuth(server.id));
		} catch (e) {
			toast.error(message(e));
			busyId = null;
		}
	}

	async function disconnect(server: McpServer) {
		busyId = server.id;
		try {
			await disconnectMcpOAuth(server.id);
			await refresh();
		} catch (e) {
			toast.error(message(e));
		} finally {
			busyId = null;
		}
	}

	async function confirmDelete() {
		if (!deleting) return;
		try {
			await deleteMcpServer(deleting.id);
			deleteOpen = false;
			await refresh();
		} catch (e) {
			toast.error(message(e));
		}
	}

	const statusClass: Record<string, string> = {
		connected: 'bg-emerald-500',
		error: 'bg-destructive',
		needs_reauth: 'bg-amber-500',
		unknown: 'bg-muted-foreground/40'
	};
	const statusText = (status: string) =>
		t(`mcp.status.${status in statusClass ? status : 'unknown'}` as MessageKey);
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="mcp-settings">
	<div class="flex flex-wrap items-start gap-3">
		<div class="flex flex-1 flex-col gap-1">
			<h2 class="text-base font-semibold">{t('mcp.title')}</h2>
			<p class="text-sm text-muted-foreground">{t('mcp.help')}</p>
		</div>
		<Button variant="outline" onclick={() => (importOpen = true)}>
			<FileJson />{t('mcp.import.button')}
		</Button>
		<Button onclick={add}><Plus />{t('mcp.add')}</Button>
	</div>

	{#if servers.isError}
		<p role="alert" class="text-sm text-destructive">{servers.error?.message}</p>
	{:else if !servers.data}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else if servers.data.length === 0}
		<div class="flex flex-col items-center gap-2 rounded-md border border-dashed p-8 text-center">
			<Server class="size-6 text-muted-foreground" />
			<p class="font-medium">{t('mcp.empty.title')}</p>
			<p class="max-w-md text-sm text-muted-foreground">{t('mcp.empty.body')}</p>
		</div>
	{:else}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each servers.data as server (server.id)}
				<li class="flex flex-col gap-2 p-3 sm:flex-row sm:items-center" data-server={server.name}>
					<div class="flex min-w-0 flex-1 flex-col gap-0.5">
						<div class="flex flex-wrap items-center gap-2">
							<span
								class={cn('size-2 rounded-full', statusClass[server.status] ?? statusClass.unknown)}
							></span>
							<span class="font-mono text-sm font-medium">{server.name}</span>
							<span class="text-xs text-muted-foreground">
								{t(`mcp.transport.${server.transport}`)}
							</span>
							<span class="text-xs" data-testid="mcp-status">{statusText(server.status)}</span>
							{#if !server.enabled}
								<span class="text-xs text-muted-foreground">{t('mcp.disabled')}</span>
							{/if}
						</div>
						<p class="truncate font-mono text-xs text-muted-foreground">
							{server.transport === 'Http'
								? server.url
								: [server.command, ...server.args].join(' ')}
						</p>
						<p class="text-xs text-muted-foreground">
							{t('mcp.toolCount', { count: server.toolCount })}
							{#if server.usedBy.length}· {t('mcp.usedBy', {
									agents: server.usedBy.join(', ')
								})}{/if}
						</p>
						<AvatarStack agents={usersOf(agents.data, 'mcpServer', server.id)} />
						{#if server.lastError}
							<p class="text-xs text-destructive">{server.lastError}</p>
						{/if}
					</div>
					<div class="flex flex-wrap gap-1">
						{#if server.auth === 'OAuth'}
							{#if server.oAuthConnected}
								<Button
									variant="ghost"
									size="sm"
									disabled={busyId === server.id}
									onclick={() => disconnect(server)}
								>
									<Plug />{t('mcp.oauth.disconnect')}
								</Button>
							{:else}
								<Button
									variant="outline"
									size="sm"
									disabled={busyId === server.id}
									onclick={() => connect(server)}
								>
									<PlugZap />{t('mcp.oauth.connect')}
								</Button>
							{/if}
						{/if}
						<Button variant="ghost" size="sm" onclick={() => openTest(server)}>
							<FlaskConical />{t('mcp.test')}
						</Button>
						<Button
							variant="ghost"
							size="icon"
							aria-label={t('mcp.edit', { name: server.name })}
							disabled={busyId === server.id}
							onclick={() => edit(server)}
						>
							<Pencil />
						</Button>
						<Button
							variant="ghost"
							size="icon"
							aria-label={t('mcp.delete', { name: server.name })}
							onclick={() => {
								deleting = server;
								deleteOpen = true;
							}}
						>
							<Trash2 />
						</Button>
					</div>
				</li>
			{/each}
		</ul>
	{/if}
</Card>

<McpServerDialog
	bind:open={editorOpen}
	server={editing?.server ?? null}
	etag={editing?.etag ?? ''}
	onsaved={saved}
/>
<McpImportDialog bind:open={importOpen} onimported={() => refresh()} />

<Dialog
	bind:open={testOpen}
	title={t('mcp.testTitle', { name: testing?.name ?? '' })}
	class="max-h-[85vh] max-w-2xl overflow-y-auto"
>
	<div class="flex flex-col gap-4 p-5" data-testid="mcp-test-dialog">
		<h2 class="text-base font-semibold">{t('mcp.testTitle', { name: testing?.name ?? '' })}</h2>
		{#if testing?.transport === 'Stdio'}
			<p class="text-sm text-muted-foreground">{t('mcp.testStdioHelp')}</p>
			<div class="flex items-end gap-2">
				<div class="flex flex-1 flex-col gap-1.5">
					<Label for="mcp-test-agent">{t('mcp.testAgent')}</Label>
					<select
						id="mcp-test-agent"
						class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
						bind:value={testAgent}
					>
						<option value="">{t('mcp.testAgentPick')}</option>
						{#each agents.data ?? [] as agent (agent.id)}
							<option value={agent.id}>{agent.name}</option>
						{/each}
					</select>
				</div>
				<Button disabled={testBusy || !testAgent} onclick={runTest}>{t('mcp.test')}</Button>
			</div>
		{/if}
		{#if testBusy}
			<p class="text-sm text-muted-foreground">{t('mcp.testing')}</p>
		{:else if testResult}
			{#if testResult.ok}
				<p class="text-sm text-emerald-700 dark:text-emerald-300" data-testid="mcp-test-ok">
					{t('mcp.testOk', {
						name: testResult.serverInfo?.name ?? testing?.name ?? '',
						version: testResult.serverInfo?.version ?? '',
						count: testResult.tools.length
					})}
				</p>
			{:else}
				<p role="alert" class="text-sm text-destructive" data-testid="mcp-test-error">
					{testResult.error}{testResult.errorCode ? ` (${testResult.errorCode})` : ''}
				</p>
			{/if}
			{#each testResult.warnings as warning, i (i)}
				<p class="text-xs text-amber-800 dark:text-amber-200">{warning}</p>
			{/each}
			<McpToolsList tools={testResult.tools} />
		{/if}
		<div class="flex justify-end">
			<Button variant="outline" onclick={() => (testOpen = false)}>{t('common.close')}</Button>
		</div>
	</div>
</Dialog>

<Dialog bind:open={deleteOpen} title={t('mcp.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('mcp.deleteTitle')}</h2>
		<p class="text-sm">{t('mcp.deleteBody', { name: deleting?.name ?? '' })}</p>
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" onclick={confirmDelete}>{t('mcp.deleteConfirm')}</Button>
		</div>
	</div>
</Dialog>

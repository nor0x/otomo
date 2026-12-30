<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { onDestroy } from 'svelte';
	import {
		CheckCircle2,
		CircleAlert,
		CircleDashed,
		Download,
		LogIn,
		RefreshCw
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		agentVersionNotice,
		checkCli,
		cliState,
		getCliStatus,
		installCli,
		installOutput,
		needsSignIn,
		queryKeys,
		signIn,
		type ExternalCliStatus,
		type TerminalLaunch
	} from '#lib/api/external-cli.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import CliTerminalDialog from './cli-terminal-dialog.svelte';

	// The CLI's status in the agent's sandbox (spec 08 §6.1, §7): installed (version), signed in, with Check, Install
	// (output shown as it comes) and Sign in (a sandbox terminal running the CLI's login command; the server checks
	// again when it closes).

	let { agentId }: { agentId: string } = $props();

	const queryClient = useQueryClient();
	const status = createQuery(() => ({
		queryKey: queryKeys.status(agentId),
		queryFn: () => getCliStatus(agentId)
	}));

	let busy = $state(false);
	let installing = $state(false);
	let output = $state('');
	let launch = $state<TerminalLaunch | null>(null);
	let terminalOpen = $state(false);
	let stopped = false;
	onDestroy(() => (stopped = true));

	const current = $derived(cliState(status.data));
	const versionNotice = $derived(agentVersionNotice(status.data));

	function set(value: ExternalCliStatus) {
		queryClient.setQueryData(queryKeys.status(agentId), value);
	}

	async function run(action: () => Promise<void>) {
		busy = true;
		try {
			await action();
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		} finally {
			busy = false;
		}
	}

	const check = () => run(async () => set(await checkCli(agentId)));

	function install() {
		void run(async () => {
			const processId = await installCli(agentId);
			installing = true;
			output = '';
			let offset = 0;
			try {
				while (!stopped) {
					const piece = await installOutput(agentId, processId, offset);
					output = (output + piece.text).slice(-20_000);
					offset = piece.nextOffset;
					if (piece.status !== 'running') {
						if (piece.exitCode !== 0) toast.error(t('agents.harness.installFailed'));
						break;
					}
					await new Promise((resolve) => setTimeout(resolve, 1000));
				}
			} finally {
				installing = false;
			}
			if (!stopped) set(await checkCli(agentId));
		});
	}

	function startSignIn() {
		void run(async () => {
			launch = await signIn(agentId);
			terminalOpen = true;
		});
	}

	// The server checks again when the terminal ends; ask for the result (a check of our own, so it is current).
	function signInClosed() {
		void run(async () => set(await checkCli(agentId)));
	}
</script>

<Card class="flex flex-col gap-3 p-4" data-testid="cli-status">
	<div class="flex flex-wrap items-center justify-between gap-2">
		<h3 class="text-sm font-medium">{t('agents.harness.status')}</h3>
		<Button size="sm" variant="outline" disabled={busy} onclick={check} data-testid="cli-check">
			<RefreshCw class={cn(busy && !installing && 'animate-spin')} />{t('agents.harness.check')}
		</Button>
	</div>
	{#if status.isError}
		<p role="alert" class="text-sm text-destructive">{status.error?.message}</p>
	{:else if status.data}
		{@const data = status.data}
		<ul class="flex flex-col gap-2 text-sm" data-testid="cli-state" data-state={current}>
			{#if current === 'unchecked'}
				<li class="flex items-center gap-2 text-muted-foreground">
					<CircleDashed class="size-4 shrink-0" />{t('agents.harness.unchecked')}
				</li>
			{:else}
				<li class="flex flex-wrap items-center gap-2">
					{#if data.installed}
						<CheckCircle2 class="size-4 shrink-0 text-status-running" />
						<span data-testid="cli-version" data-source={data.versionSource ?? ''}>
							{t('agents.harness.installed', { version: data.version ?? '?' })}
							{#if data.versionSource}
								<span class="text-muted-foreground">
									· {t(`agents.harness.source.${data.versionSource}`)}
								</span>
							{/if}
						</span>
						{#if versionNotice && versionNotice !== 'pinNotInstalled'}
							<span
								class="w-fit rounded-full border px-2 py-0.5 text-[11px] text-status-waiting"
								title={t('cliAccounts.version.testedHint', { version: data.testedVersion })}
								data-testid="cli-version-notice"
								data-notice={versionNotice}
							>
								{t(`agents.harness.versionNotice.${versionNotice}`, { tested: data.testedVersion })}
							</span>
						{/if}
					{:else}
						<CircleAlert class="size-4 shrink-0 text-status-waiting" />
						<span class="flex-1">{t('agents.harness.notInstalled')}</span>
						<Button size="sm" disabled={busy} onclick={install} data-testid="cli-install">
							<Download />{t('agents.harness.install')}
						</Button>
					{/if}
				</li>
				{#if versionNotice === 'pinNotInstalled' && data.installed}
					<li
						class="flex flex-wrap items-center gap-2"
						data-testid="cli-version-notice"
						data-notice={versionNotice}
					>
						<CircleAlert class="size-4 shrink-0 text-status-waiting" />
						<span class="flex-1">
							{t('agents.harness.versionNotice.pinNotInstalled', {
								pinned: data.pinnedVersion ?? ''
							})}
						</span>
						<Button size="sm" disabled={busy} onclick={install} data-testid="cli-install-pinned">
							<Download />{t('agents.harness.installPinned', { version: data.pinnedVersion ?? '' })}
						</Button>
					</li>
				{/if}
				{#if data.installed}
					<li class="flex flex-wrap items-center gap-2">
						{#if data.auth === 'ApiKey'}
							<CheckCircle2 class="size-4 shrink-0 text-status-running" />
							<span>{t('agents.harness.usesApiKey')}</span>
						{:else if data.signedIn}
							<CheckCircle2 class="size-4 shrink-0 text-status-running" />
							<span>{t('agents.harness.signedIn')}</span>
						{:else}
							<CircleAlert class="size-4 shrink-0 text-status-waiting" />
							<span class="flex-1">{t('agents.harness.notSignedIn')}</span>
							{#if needsSignIn(data)}
								<Button size="sm" disabled={busy} onclick={startSignIn} data-testid="cli-sign-in">
									<LogIn />{t('agents.harness.signIn')}
								</Button>
							{/if}
						{/if}
					</li>
				{/if}
			{/if}
		</ul>
		{#if installing || output}
			<pre
				{@attach scrollable}
				class="max-h-48 overflow-auto rounded-md bg-muted p-2 font-mono text-xs break-all whitespace-pre-wrap"
				data-testid="cli-install-output">{output || t('agents.harness.installing')}</pre>
		{/if}
		<p class="text-xs text-muted-foreground">
			{t('agents.harness.commands')}
			<code class="font-mono break-all">{data.installCommand}</code> ·
			<code class="font-mono break-all">{data.loginCommand}</code>
		</p>
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</Card>

<CliTerminalDialog
	bind:open={terminalOpen}
	{launch}
	title={t('agents.harness.signInTitle')}
	notice={t('agents.harness.signInNotice')}
	onclose={signInClosed}
/>

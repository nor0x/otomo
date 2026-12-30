<script lang="ts">
	import {
		Ellipsis,
		LogIn,
		LogOut,
		Pencil,
		Percent,
		RefreshCw,
		Share2,
		SquareTerminal,
		Star,
		Trash2,
		Download,
		Undo2,
		CalendarClock
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { useQueryClient } from '@tanstack/svelte-query';
	import {
		accountInstallOutput,
		accountState,
		changeAccount,
		changelogUrl,
		checkAccount,
		deleteAccount,
		installAccountCli,
		needsSignIn,
		queryKeys,
		rollbackAccountCli,
		signInAccount,
		signOutAccount,
		versionNotice,
		windowsOf,
		updatePolicies,
		type CliAccount,
		type CliAccountUpdate,
		type CliUpdatePolicy
	} from '#lib/api/cli-accounts.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import type { TerminalLaunch } from '#lib/api/external-cli.ts';
	import { formatUsd } from '#lib/api/usage.ts';
	import CliTerminalDialog from '#lib/components/agents/cli-terminal-dialog.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import Menu, { type MenuItem } from '#lib/components/ui/menu.svelte';
	import { ago, formatDateTime } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import LimitBar from './limit-bar.svelte';

	// One CLI account in Settings → Model providers (spec 28 §7): status, plan, the limit windows, usage, and its actions.

	let { account }: { account: CliAccount } = $props();

	const queryClient = useQueryClient();
	let busy = $state(false);
	let launch = $state<TerminalLaunch | null>(null);
	let terminalOpen = $state(false);
	let editing = $state<'name' | 'warn' | 'share' | 'delete' | 'signOut' | 'policy' | null>(null);
	let policyValue = $state<CliUpdatePolicy>('AutomaticTested');
	let pinnedValue = $state('');
	let editOpen = $state(false);
	let nameValue = $state('');
	let warnValue = $state('90');

	const shown = $derived(accountState(account));
	const windows = $derived(windowsOf(account));
	const subscription = $derived(account.auth === 'Subscription');
	const notice = $derived(versionNotice(account));
	const vendorPage = $derived(
		account.cli === 'Codex' ? 'https://chatgpt.com/settings' : 'https://claude.ai/settings'
	);

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: queryKeys.accounts });
	}

	async function run(action: () => Promise<unknown>, done?: string) {
		busy = true;
		try {
			await action();
			if (done) toast.success(done);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.detail || error.title : String(error));
		} finally {
			busy = false;
			await refresh();
		}
	}

	const check = () => run(() => checkAccount(account.id, subscription));

	function signIn() {
		void run(async () => {
			launch = await signInAccount(account.id);
			terminalOpen = true;
		});
	}

	/** The server checks the sign-in again when the terminal closes (§6.2 step 5). */
	function signInClosed() {
		launch = null;
		void run(() => checkAccount(account.id, false));
	}

	function update(body: CliAccountUpdate, done?: string) {
		editOpen = false;
		void run(() => changeAccount(account.id, body), done);
	}

	function updateCli() {
		void run(async () => {
			const processId = await installAccountCli(account.id);
			toast.info(t('cliAccounts.updating'));
			let offset = 0;
			for (;;) {
				const piece = await accountInstallOutput(account.id, processId, offset);
				offset = piece.nextOffset;
				if (piece.status !== 'running') {
					if (piece.exitCode !== 0) throw new Error(t('cliAccounts.updateFailed'));
					break;
				}
				await new Promise((resolve) => setTimeout(resolve, 1000));
			}
			// The installed version and the one a rollback returns to (spec 28 §6.12).
			await checkAccount(account.id, false);
		}, t('cliAccounts.updated'));
	}

	function rollback() {
		const version = account.previousCliVersion;
		void run(
			() => rollbackAccountCli(account.id),
			t('cliAccounts.rolledBack', { version: version ?? '' })
		);
	}

	function open(kind: NonNullable<typeof editing>) {
		editing = kind;
		nameValue = account.name;
		warnValue = String(account.warnAtPercent);
		policyValue = account.updatePolicy;
		pinnedValue =
			account.pinnedCliVersion ?? account.cliVersion?.match(/\d+\.\d+\.\d+\S*/)?.[0] ?? '';
		editOpen = true;
	}

	const items = $derived<MenuItem[]>([
		{ label: t('cliAccounts.rename'), icon: Pencil, onselect: () => open('name') },
		...(account.isDefault
			? []
			: [
					{
						label: t('cliAccounts.makeDefault'),
						icon: Star,
						onselect: () => update({ isDefault: true })
					}
				]),
		{
			label: account.shareWithAllSandboxes ? t('cliAccounts.stopSharing') : t('cliAccounts.share'),
			icon: Share2,
			onselect: () =>
				account.shareWithAllSandboxes ? update({ shareWithAllSandboxes: false }) : open('share')
		},
		...(subscription
			? [{ label: t('cliAccounts.warnAt'), icon: Percent, onselect: () => open('warn') }]
			: []),
		...(subscription
			? [
					{
						label:
							account.updateAvailable && account.latestCliVersion
								? t('cliAccounts.updateTo', { version: account.latestCliVersion })
								: t('cliAccounts.updateCli'),
						icon: Download,
						onselect: updateCli
					},
					{
						label: t('cliAccounts.updatePolicy.menu'),
						icon: CalendarClock,
						onselect: () => open('policy')
					},
					...(account.previousCliVersion
						? [
								{
									label: t('cliAccounts.rollBackTo', { version: account.previousCliVersion }),
									icon: Undo2,
									onselect: rollback
								}
							]
						: [])
				]
			: []),
		...(subscription && account.status === 'SignedIn'
			? [{ label: t('cliAccounts.signOut'), icon: LogOut, onselect: () => open('signOut') }]
			: []),
		{
			label: t('cliAccounts.delete'),
			icon: Trash2,
			destructive: true,
			onselect: () => open('delete')
		}
	]);

	function periodAmount(totals: CliAccount['usage']['today']): string {
		return formatUsd(subscription ? totals.valueUsd : totals.costUsd);
	}
</script>

<li
	class="flex min-w-0 flex-col gap-3 rounded-lg border p-4"
	data-testid="cli-account-card"
	data-account={account.name}
	data-status={account.status}
>
	<div class="flex min-w-0 items-start gap-3">
		<SquareTerminal class="mt-0.5 size-5 shrink-0 text-muted-foreground" />
		<div class="flex min-w-0 flex-1 flex-col gap-0.5">
			<div class="flex min-w-0 flex-wrap items-center gap-2">
				<span class="truncate font-medium">{account.name}</span>
				{#if account.isDefault}
					<span
						class="rounded-full border px-2 py-0.5 text-[11px] text-muted-foreground"
						data-testid="cli-account-default"
					>
						{t('cliAccounts.default')}
					</span>
				{/if}
				{#if account.shareWithAllSandboxes}
					<span class="rounded-full border px-2 py-0.5 text-[11px] text-muted-foreground">
						{t('cliAccounts.shared')}
					</span>
				{/if}
			</div>
			<span class="truncate text-xs text-muted-foreground">
				{t(`agents.harness.cli.${account.cli}`)}
				· {t(`cliAccounts.auth.${account.auth}`)}
				{#if account.plan}· {account.plan}{/if}
				{#if account.cliVersion}
					·
					<a
						href={changelogUrl(account.cli)}
						target="_blank"
						rel="noreferrer"
						class="hover:underline"
						title={account.cliUpdatedAt
							? t('cliAccounts.version.updatedAt', { when: ago(account.cliUpdatedAt) })
							: t('cliAccounts.version.changelog')}
						data-testid="cli-account-version"
					>
						v{account.cliVersion}
					</a>
				{/if}
			</span>
			{#if notice}
				<span
					class={cn(
						'w-fit rounded-full border px-2 py-0.5 text-[11px]',
						notice === 'updateAvailable' ? 'text-muted-foreground' : 'text-status-waiting'
					)}
					title={notice === 'updateAvailable'
						? undefined
						: t('cliAccounts.version.testedHint', { version: account.testedCliVersion ?? '?' })}
					data-testid="cli-account-version-notice"
					data-notice={notice}
				>
					{t(`cliAccounts.version.${notice}`, {
						version: account.latestCliVersion ?? '',
						tested: account.testedCliVersion ?? '?'
					})}
				</span>
			{/if}
			<span
				class={cn(
					'text-xs',
					shown === 'signedIn' && 'text-status-ok',
					(shown === 'expiresSoon' || shown === 'notSignedIn') && 'text-status-waiting',
					(shown === 'expired' || shown === 'error') && 'text-status-error'
				)}
				data-testid="cli-account-status"
			>
				{#if shown === 'expiresSoon' && account.credentialExpiresAt}
					{t('cliAccounts.status.expiresIn', { when: ago(account.credentialExpiresAt) })}
				{:else}
					{t(`cliAccounts.status.${shown}`)}
				{/if}
			</span>
		</div>
		<Menu {items}>
			{#snippet trigger({ props })}
				<Button
					{...props}
					variant="ghost"
					size="icon"
					aria-label={t('cliAccounts.actions', { name: account.name })}
				>
					<Ellipsis />
				</Button>
			{/snippet}
		</Menu>
	</div>

	{#if subscription && windows.length > 0}
		<div class="grid gap-3 sm:grid-cols-2" data-testid="cli-account-limits">
			{#each windows as window (window.key)}
				<LimitBar {window} warnAtPercent={account.warnAtPercent} />
			{/each}
		</div>
		{#if account.limits?.observedAt}
			<p class="text-xs text-muted-foreground" title={formatDateTime(account.limits.observedAt)}>
				{t(`cliAccounts.limit.asOf.${account.limits.source ?? 'Run'}`, {
					when: ago(account.limits.observedAt)
				})}
			</p>
		{/if}
	{:else if subscription && account.status === 'SignedIn'}
		<p class="text-xs text-muted-foreground">{t('cliAccounts.limit.none')}</p>
	{/if}

	{#if subscription}
		<p class="text-xs text-muted-foreground" data-testid="cli-account-update-policy">
			{account.updatePolicy === 'Pinned'
				? t('cliAccounts.updatePolicy.status.Pinned', { version: account.pinnedCliVersion ?? '?' })
				: t(`cliAccounts.updatePolicy.status.${account.updatePolicy}`)}
			{#if account.lastUpdateCheckAt}
				· <span title={formatDateTime(account.lastUpdateCheckAt)}>
					{t('cliAccounts.updatePolicy.checked', { when: ago(account.lastUpdateCheckAt) })}
				</span>
			{/if}
		</p>
		{#if account.lastUpdateError}
			<p class="text-xs break-words text-destructive" data-testid="cli-account-update-error">
				{account.lastUpdateError}
			</p>
		{/if}
	{/if}

	{#if account.lastCheckError}
		<p class="text-xs break-words text-destructive">{account.lastCheckError}</p>
	{/if}

	<dl class="grid grid-cols-3 gap-2 text-xs" data-testid="cli-account-usage">
		{#each [['today', account.usage.today], ['last7Days', account.usage.last7Days], ['last30Days', account.usage.last30Days]] as const as [period, totals] (period)}
			<div class="flex min-w-0 flex-col">
				<dt class="truncate text-muted-foreground">{t(`cliAccounts.usage.${period}`)}</dt>
				<dd class="font-medium tabular-nums">{periodAmount(totals)}</dd>
			</div>
		{/each}
	</dl>
	<p class="text-xs text-muted-foreground">
		{subscription ? t('cliAccounts.usage.value') : t('cliAccounts.usage.spend')}
		· {t('cliAccounts.agentCount', { count: account.agentCount })}
	</p>

	<div class="flex flex-wrap gap-2">
		{#if needsSignIn(account)}
			<Button size="sm" disabled={busy} onclick={signIn} data-testid="cli-account-sign-in">
				<LogIn />
				{account.status === 'NotSignedIn' ? t('cliAccounts.signIn') : t('cliAccounts.signInAgain')}
			</Button>
		{/if}
		<Button
			size="sm"
			variant="outline"
			disabled={busy}
			onclick={check}
			data-testid="cli-account-check"
		>
			<RefreshCw class={cn(busy && 'animate-spin')} />{t('cliAccounts.check')}
		</Button>
	</div>
</li>

<CliTerminalDialog
	bind:open={terminalOpen}
	{launch}
	title={t('cliAccounts.signInTitle', { name: account.name })}
	notice={t('cliAccounts.signInNotice')}
	onclose={signInClosed}
/>

<Dialog
	bind:open={editOpen}
	title={editing === 'delete' ? t('cliAccounts.delete') : t('cliAccounts.edit')}
>
	<div class="flex flex-col gap-4 p-5" data-testid="cli-account-edit">
		{#if editing === 'name'}
			<div class="flex flex-col gap-1.5">
				<Label for="cli-account-name">{t('cliAccounts.name')}</Label>
				<Input id="cli-account-name" bind:value={nameValue} maxlength={100} />
			</div>
			<div class="flex justify-end gap-2">
				<Button variant="ghost" onclick={() => (editOpen = false)}>{t('common.cancel')}</Button>
				<Button disabled={!nameValue.trim()} onclick={() => update({ name: nameValue.trim() })}>
					{t('common.save')}
				</Button>
			</div>
		{:else if editing === 'warn'}
			<div class="flex flex-col gap-1.5">
				<Label for="cli-account-warn">{t('cliAccounts.warnAt')}</Label>
				<Input id="cli-account-warn" type="number" min="0" max="100" bind:value={warnValue} />
				<p class="text-xs text-muted-foreground">{t('cliAccounts.warnAtHelp')}</p>
			</div>
			<div class="flex justify-end gap-2">
				<Button variant="ghost" onclick={() => (editOpen = false)}>{t('common.cancel')}</Button>
				<Button
					onclick={() =>
						update({
							warnAtPercent: Math.min(100, Math.max(0, Math.round(Number(warnValue) || 0)))
						})}
				>
					{t('common.save')}
				</Button>
			</div>
		{:else if editing === 'policy'}
			<fieldset class="flex flex-col gap-2">
				<legend class="mb-1 text-sm font-medium">{t('cliAccounts.updatePolicy.title')}</legend>
				{#each updatePolicies as policy (policy)}
					<label class="flex items-start gap-2 text-sm">
						<input
							type="radio"
							name="cli-update-policy"
							value={policy}
							bind:group={policyValue}
							class="mt-1"
						/>
						<span class="flex flex-col">
							<span>{t(`cliAccounts.updatePolicy.option.${policy}`)}</span>
							<span class="text-xs text-muted-foreground">
								{t(`cliAccounts.updatePolicy.help.${policy}`, {
									tested: account.testedCliVersion ?? '?'
								})}
							</span>
						</span>
					</label>
				{/each}
			</fieldset>
			{#if policyValue === 'Pinned'}
				<div class="flex flex-col gap-1.5">
					<Label for="cli-account-pin">{t('cliAccounts.updatePolicy.pinnedVersion')}</Label>
					<Input
						id="cli-account-pin"
						bind:value={pinnedValue}
						maxlength={50}
						placeholder="2.1.346"
					/>
				</div>
			{/if}
			<p class="text-xs text-muted-foreground">{t('cliAccounts.updatePolicy.windowHint')}</p>
			<div class="flex justify-end gap-2">
				<Button variant="ghost" onclick={() => (editOpen = false)}>{t('common.cancel')}</Button>
				<Button
					disabled={policyValue === 'Pinned' && !pinnedValue.trim()}
					data-testid="cli-account-policy-save"
					onclick={() =>
						update({
							updatePolicy: policyValue,
							pinnedCliVersion: policyValue === 'Pinned' ? pinnedValue.trim() : null
						})}
				>
					{t('common.save')}
				</Button>
			</div>
		{:else if editing === 'share'}
			<p class="text-sm">{t('cliAccounts.shareWarning')}</p>
			<div class="flex justify-end gap-2">
				<Button variant="ghost" onclick={() => (editOpen = false)}>{t('common.cancel')}</Button>
				<Button onclick={() => update({ shareWithAllSandboxes: true })}>
					{t('cliAccounts.share')}
				</Button>
			</div>
		{:else if editing === 'signOut' || editing === 'delete'}
			<p class="text-sm">
				{editing === 'delete'
					? t('cliAccounts.deleteConfirm', { name: account.name })
					: t('cliAccounts.signOutConfirm', { name: account.name })}
			</p>
			{#if subscription}
				<p class="text-xs text-muted-foreground">
					{t('cliAccounts.revokeHint')}
					<a href={vendorPage} target="_blank" rel="noreferrer" class="underline">{vendorPage}</a>
				</p>
			{/if}
			<div class="flex justify-end gap-2">
				<Button variant="ghost" onclick={() => (editOpen = false)}>{t('common.cancel')}</Button>
				<Button
					variant="destructive"
					data-testid="cli-account-confirm"
					onclick={() => {
						editOpen = false;
						void run(
							() => (editing === 'delete' ? deleteAccount(account.id) : signOutAccount(account.id)),
							editing === 'delete' ? t('cliAccounts.deleted') : undefined
						);
					}}
				>
					{editing === 'delete' ? t('cliAccounts.delete') : t('cliAccounts.signOut')}
				</Button>
			</div>
		{/if}
	</div>
</Dialog>

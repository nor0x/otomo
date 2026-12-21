<script lang="ts">
	import { ShieldAlert } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { useQueryClient } from '@tanstack/svelte-query';
	import {
		accountAuthModes,
		checkAccount,
		createAccount,
		queryKeys,
		signInAccount,
		type CliAccount,
		type CliAccountAuth
	} from '#lib/api/cli-accounts.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { cliKinds, type ExternalCliKind, type TerminalLaunch } from '#lib/api/external-cli.ts';
	import CliTerminalDialog from '#lib/components/agents/cli-terminal-dialog.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Adding a CLI account (spec 28 §6.1): the CLI, a name, the auth mode (and the key for API-key accounts), the terms
	// notice to acknowledge; a subscription account goes on to the sign-in terminal (§6.2).

	let {
		open = $bindable(false),
		cli: initialCli = 'ClaudeCode',
		oncreated
	}: {
		open?: boolean;
		cli?: ExternalCliKind;
		oncreated?: (account: CliAccount) => void;
	} = $props();

	const queryClient = useQueryClient();
	let cli = $state<ExternalCliKind>('ClaudeCode');
	let name = $state('');
	let auth = $state<CliAccountAuth>('Subscription');
	let apiKey = $state('');
	let acknowledged = $state(false);
	let busy = $state(false);
	let error = $state<string | null>(null);
	let created = $state<CliAccount | null>(null);
	let launch = $state<TerminalLaunch | null>(null);
	let terminalOpen = $state(false);

	const defaultName = $derived(
		`${t(`agents.harness.cli.${cli}`)}${auth === 'ApiKey' ? ` · ${t('cliAccounts.auth.ApiKey')}` : ''}`
	);

	$effect(() => {
		if (!open) return;
		cli = initialCli;
		name = '';
		auth = 'Subscription';
		apiKey = '';
		acknowledged = false;
		error = null;
		created = null;
	});

	const valid = $derived(acknowledged && (auth === 'Subscription' || apiKey.trim().length > 0));

	async function add() {
		busy = true;
		error = null;
		try {
			const account = await createAccount({
				name: name.trim() || defaultName,
				cli,
				auth,
				apiKey: auth === 'ApiKey' ? apiKey.trim() : null,
				acknowledgeTerms: true
			});
			created = account;
			await queryClient.invalidateQueries({ queryKey: queryKeys.accounts });
			oncreated?.(account);
			if (auth === 'Subscription') {
				launch = await signInAccount(account.id);
				open = false;
				terminalOpen = true;
			} else {
				open = false;
				toast.success(t('cliAccounts.added'));
			}
		} catch (e) {
			error = e instanceof ApiError ? e.detail || e.title : String(e);
		} finally {
			busy = false;
		}
	}

	async function signInClosed() {
		launch = null;
		if (!created) return;
		try {
			await checkAccount(created.id, false);
		} finally {
			await queryClient.invalidateQueries({ queryKey: queryKeys.accounts });
		}
	}
</script>

<Dialog bind:open title={t('cliAccounts.add')} class="max-h-[85vh] overflow-y-auto">
	<form
		class="flex flex-col gap-4 p-5"
		data-testid="cli-account-dialog"
		onsubmit={(e) => {
			e.preventDefault();
			if (valid && !busy) void add();
		}}
	>
		<h2 class="text-base font-semibold">{t('cliAccounts.add')}</h2>
		<fieldset class="flex flex-col gap-2">
			<legend class="mb-1 text-sm font-medium">{t('agents.harness.cli')}</legend>
			<div class="flex flex-wrap gap-4">
				{#each cliKinds as kind (kind)}
					<label class="flex items-center gap-2 text-sm">
						<input
							type="radio"
							name="cli-account-cli"
							class="accent-primary"
							checked={cli === kind}
							onchange={() => (cli = kind)}
							data-testid="cli-account-cli-{kind}"
						/>
						{t(`agents.harness.cli.${kind}`)}
					</label>
				{/each}
			</div>
		</fieldset>
		<div class="flex flex-col gap-1.5">
			<Label for="cli-account-new-name">{t('cliAccounts.name')}</Label>
			<Input
				id="cli-account-new-name"
				bind:value={name}
				placeholder={defaultName}
				maxlength={100}
				data-testid="cli-account-name"
			/>
			<p class="text-xs text-muted-foreground">{t('cliAccounts.nameHelp')}</p>
		</div>
		<fieldset class="flex flex-col gap-2">
			<legend class="mb-1 text-sm font-medium">{t('agents.harness.auth')}</legend>
			{#each accountAuthModes as mode (mode)}
				<label class="flex items-start gap-3">
					<input
						type="radio"
						name="cli-account-auth"
						class="mt-1 accent-primary"
						checked={auth === mode}
						onchange={() => (auth = mode)}
						data-testid="cli-account-auth-{mode}"
					/>
					<span class="flex flex-col">
						<span class="text-sm">{t(`cliAccounts.auth.${mode}`)}</span>
						<span class="text-xs text-muted-foreground">{t(`cliAccounts.auth.${mode}Help`)}</span>
					</span>
				</label>
			{/each}
			{#if auth === 'ApiKey'}
				<div class="flex flex-col gap-1.5 pl-7">
					<Label for="cli-account-key">{t('cliAccounts.apiKey')}</Label>
					<Input
						id="cli-account-key"
						type="password"
						autocomplete="off"
						bind:value={apiKey}
						data-testid="cli-account-key"
					/>
					<p class="text-xs text-muted-foreground">{t('cliAccounts.apiKeyHelp')}</p>
				</div>
			{/if}
		</fieldset>
		<section
			class="flex flex-col gap-2 rounded-lg border border-status-waiting/40 bg-status-waiting/5 p-4"
		>
			<h3 class="flex items-center gap-2 text-sm font-medium">
				<ShieldAlert class="size-4 shrink-0" />{t('agents.harness.termsTitle')}
			</h3>
			<p class="text-sm">{t('agents.harness.terms')}</p>
			<p class="text-sm">{t('cliAccounts.termsShared')}</p>
			<label class="flex items-start gap-2 text-sm">
				<input
					type="checkbox"
					class="mt-1 accent-primary"
					bind:checked={acknowledged}
					data-testid="cli-account-terms"
				/>
				{t('cliAccounts.termsAcknowledge')}
			</label>
		</section>
		{#if error}
			<p role="alert" class="text-sm text-destructive">{error}</p>
		{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" type="button" onclick={() => (open = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={!valid || busy} data-testid="cli-account-create">
				{auth === 'Subscription' ? t('cliAccounts.addAndSignIn') : t('cliAccounts.addAccount')}
			</Button>
		</div>
	</form>
</Dialog>

<CliTerminalDialog
	bind:open={terminalOpen}
	{launch}
	title={t('cliAccounts.signInTitle', { name: created?.name ?? '' })}
	notice={t('cliAccounts.signInNotice')}
	onclose={signInClosed}
/>

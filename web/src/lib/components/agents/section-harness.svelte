<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { issuesFor, type AgentConfig, type ConfigIssue } from '#lib/api/agents.ts';
	import {
		authModes,
		cliKinds,
		getCliStatus,
		permissionModes,
		queryKeys as cliKeys
	} from '#lib/api/external-cli.ts';
	import { listSecrets } from '#lib/api/secrets.ts';
	import { accountFor, listAccounts, queryKeys as accountKeys } from '#lib/api/cli-accounts.ts';
	import AccountSummary from '#lib/components/cli-accounts/account-summary.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';
	import CliStatusCard from './cli-status-card.svelte';
	import CliTermsNotice from './cli-terms-notice.svelte';
	import IssueList from './issue-list.svelte';

	// Agent editor → Harness (spec 08 §7): native (otomo's own agent loop) or an external CLI agent running a vendor's
	// CLI in the sandbox, with the CLI, model, sign-in (subscription or API key), permission mode, the CLI's status and
	// the terms-of-service notice.

	let {
		config = $bindable(),
		agentId,
		savedExternal,
		errors = [],
		warnings = []
	}: {
		config: AgentConfig;
		agentId: string;
		/** Whether the saved version is an external CLI agent (status and terms need the saved settings). */
		savedExternal: boolean;
		errors?: ConfigIssue[];
		warnings?: ConfigIssue[];
	} = $props();

	const external = $derived(config.harness.kind === 'ExternalCli');
	const cli = $derived(config.harness.externalCli);
	const secrets = createQuery(() => ({
		queryKey: ['secrets'],
		queryFn: listSecrets,
		enabled: external
	}));

	const accounts = createQuery(() => ({
		queryKey: accountKeys.accounts,
		queryFn: listAccounts,
		enabled: external
	}));
	const cliAccounts = $derived((accounts.data ?? []).filter((a) => a.cli === cli?.cli));
	const account = $derived(
		cli?.auth === 'Account' ? accountFor(accounts.data, cli.cli, cli.accountId) : null
	);
	const defaultAccount = $derived(cliAccounts.find((a) => a.isDefault) ?? null);

	// The saved agent's CLI status (shared with the status card): the newest release for "Update pin" (spec 28 §6.14).
	const cliStatus = createQuery(() => ({
		queryKey: cliKeys.status(agentId),
		queryFn: () => getCliStatus(agentId),
		enabled: external && savedExternal
	}));
	const release = $derived(cliStatus.data?.cli === cli?.cli ? cliStatus.data : null);
	const pinUpdate = $derived(
		release?.pinUpdate && release.pinnedVersion === (cli?.cliVersion ?? null)
			? release.pinUpdate
			: null
	);

	function setKind(kind: 'Native' | 'ExternalCli') {
		config.harness = {
			kind,
			externalCli:
				kind === 'ExternalCli'
					? (config.harness.externalCli ?? {
							cli: 'ClaudeCode',
							model: null,
							cliVersion: null,
							auth: 'Account',
							apiKeySecretId: null,
							accountId: null,
							permissionMode: 'AskOtomo',
							extraArgs: []
						})
					: null
		};
	}

	function update(patch: Partial<NonNullable<AgentConfig['harness']['externalCli']>>) {
		if (!config.harness.externalCli) return;
		config.harness.externalCli = { ...config.harness.externalCli, ...patch };
	}

	/** A text field's trimmed value; empty means the default (null). */
	function inputValue(e: Event): string | null {
		return (e.currentTarget as HTMLInputElement).value.trim() || null;
	}

	const extraArgs = $derived(cli?.extraArgs.join('\n') ?? '');
</script>

<div class="flex flex-col gap-6" data-testid="section-harness">
	<fieldset class="flex flex-col gap-2">
		<legend class="mb-1 text-sm font-medium">{t('agents.harness.kind')}</legend>
		{#each ['Native', 'ExternalCli'] as const as kind (kind)}
			<label class="flex items-start gap-3">
				<input
					type="radio"
					name="agent-harness-kind"
					class="mt-1 accent-primary"
					value={kind}
					checked={config.harness.kind === kind}
					onchange={() => setKind(kind)}
					data-testid="harness-{kind}"
				/>
				<span class="flex flex-col">
					<span class="text-sm">{t(`agents.harness.${kind}`)}</span>
					<span class="text-xs text-muted-foreground">{t(`agents.harness.${kind}Help`)}</span>
				</span>
			</label>
		{/each}
		<IssueList issues={issuesFor(errors, 'harness.kind')} />
		{#if external && !config.sandbox.enabled}
			<p class="text-xs text-status-waiting">
				{t('agents.harness.needsSandbox')}
				<a href="/agents/{agentId}/settings/sandbox" class="underline">
					{t('agents.section.sandbox')}
				</a>
			</p>
		{/if}
	</fieldset>

	{#if external && cli}
		<fieldset class="flex flex-col gap-2">
			<legend class="mb-1 text-sm font-medium">{t('agents.harness.cli')}</legend>
			<div class="flex flex-wrap gap-4">
				{#each cliKinds as kind (kind)}
					<label class="flex items-center gap-2 text-sm">
						<input
							type="radio"
							name="agent-harness-cli"
							class="accent-primary"
							checked={cli.cli === kind}
							onchange={() => update({ cli: kind, accountId: null })}
							data-testid="harness-cli-{kind}"
						/>
						{t(`agents.harness.cli.${kind}`)}
					</label>
				{/each}
			</div>
		</fieldset>

		<div class="grid gap-4 sm:grid-cols-2">
			<div class="flex flex-col gap-1.5">
				<Label for="agent-harness-model">{t('agents.harness.model')}</Label>
				<Input
					id="agent-harness-model"
					value={cli.model ?? ''}
					placeholder={t('agents.harness.modelDefault')}
					maxlength={200}
					oninput={(e: Event) => update({ model: inputValue(e) })}
				/>
				<p class="text-xs text-muted-foreground">{t('agents.harness.modelHelp')}</p>
				<IssueList issues={issuesFor(errors, 'harness.externalCli.model')} />
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="agent-harness-version">{t('agents.harness.version')}</Label>
				<Input
					id="agent-harness-version"
					value={cli.cliVersion ?? ''}
					placeholder={t('agents.harness.versionLatest')}
					maxlength={50}
					oninput={(e: Event) => update({ cliVersion: inputValue(e) })}
				/>
				{#if pinUpdate}
					<p
						class="flex flex-wrap items-center gap-2 text-xs text-muted-foreground"
						data-testid="harness-pin-update"
					>
						{t('agents.harness.pinUpdate', { version: pinUpdate })}
						<button
							type="button"
							class="underline"
							onclick={() => update({ cliVersion: pinUpdate })}
							data-testid="harness-pin-update-action"
						>
							{t('agents.harness.pinUpdateAction')}
						</button>
					</p>
				{:else if release?.latestVersion && !cli.cliVersion}
					<p class="text-xs text-muted-foreground">
						{t('agents.harness.versionLatestKnown', {
							latest: release.latestVersion,
							tested: release.testedVersion
						})}
					</p>
				{/if}
				<IssueList issues={issuesFor(errors, 'harness.externalCli.cliVersion')} />
			</div>
		</div>

		<fieldset class="flex flex-col gap-2">
			<legend class="mb-1 text-sm font-medium">{t('agents.harness.auth')}</legend>
			{#each authModes as mode (mode)}
				<label class="flex items-start gap-3">
					<input
						type="radio"
						name="agent-harness-auth"
						class="mt-1 accent-primary"
						checked={cli.auth === mode}
						onchange={() =>
							update({
								auth: mode,
								apiKeySecretId: mode === 'ApiKey' ? cli.apiKeySecretId : null,
								accountId: mode === 'Account' ? cli.accountId : null
							})}
						data-testid="harness-auth-{mode}"
					/>
					<span class="flex flex-col">
						<span class="text-sm">{t(`agents.harness.auth.${mode}`)}</span>
						<span class="text-xs text-muted-foreground">
							{t(`agents.harness.auth.${mode}Help`)}
						</span>
					</span>
				</label>
			{/each}
			{#if cli.auth === 'Account'}
				<div class="flex flex-col gap-1.5 pl-7">
					<Label for="agent-harness-account">{t('agents.harness.account')}</Label>
					<select
						id="agent-harness-account"
						class="h-9 rounded-md border border-input bg-surface px-3 text-sm shadow-xs"
						value={cli.accountId ?? ''}
						onchange={(e) => update({ accountId: e.currentTarget.value || null })}
						data-testid="harness-account"
					>
						<option value="">
							{defaultAccount
								? t('agents.harness.accountDefault', { name: defaultAccount.name })
								: t('agents.harness.accountDefaultNone')}
						</option>
						{#each cliAccounts as option (option.id)}
							<option value={option.id}>{option.name}</option>
						{/each}
					</select>
					{#if cliAccounts.length === 0 && accounts.isSuccess}
						<p class="text-xs text-status-waiting">
							{t('agents.harness.accountNone')}
							<a href="/settings/providers" class="underline">{t('settings.providers')}</a>
						</p>
					{/if}
					<IssueList issues={issuesFor(errors, 'harness.externalCli.accountId')} />
				</div>
			{:else if cli.auth === 'ApiKey'}
				<div class="flex flex-col gap-1.5 pl-7">
					<Label for="agent-harness-secret">{t('agents.harness.secret')}</Label>
					<select
						id="agent-harness-secret"
						class="h-9 rounded-md border border-input bg-surface px-3 text-sm shadow-xs"
						value={cli.apiKeySecretId ?? ''}
						onchange={(e) => update({ apiKeySecretId: e.currentTarget.value || null })}
						data-testid="harness-secret"
					>
						<option value="">{t('agents.harness.secretNone')}</option>
						{#each secrets.data ?? [] as secret (secret.id)}
							<option value={secret.id}>{secret.name}</option>
						{/each}
					</select>
					<p class="text-xs text-muted-foreground">
						{t('agents.harness.secretHelp')}
						<a href="/settings/secrets" class="underline">{t('settings.secrets')}</a>
					</p>
					<IssueList issues={issuesFor(errors, 'harness.externalCli.apiKeySecretId')} />
				</div>
			{/if}
			<div data-testid="harness-auth-warnings">
				<IssueList issues={issuesFor(warnings, 'harness.externalCli.auth')} warning />
			</div>
		</fieldset>

		<fieldset class="flex flex-col gap-2">
			<legend class="mb-1 text-sm font-medium">{t('agents.harness.permissions')}</legend>
			{#each permissionModes as mode (mode)}
				<label class="flex items-start gap-3">
					<input
						type="radio"
						name="agent-harness-permissions"
						class="mt-1 accent-primary"
						checked={cli.permissionMode === mode}
						onchange={() => update({ permissionMode: mode })}
						data-testid="harness-permission-{mode}"
					/>
					<span class="flex flex-col">
						<span class="text-sm">{t(`agents.harness.permission.${mode}`)}</span>
						<span class="text-xs text-muted-foreground">
							{t(`agents.harness.permission.${mode}Help`)}
						</span>
					</span>
				</label>
			{/each}
			<div data-testid="harness-permission-warnings">
				<IssueList issues={issuesFor(warnings, 'harness.externalCli.permissionMode')} warning />
			</div>
		</fieldset>

		<div class="flex flex-col gap-1.5">
			<Label for="agent-harness-args">{t('agents.harness.extraArgs')}</Label>
			<textarea
				id="agent-harness-args"
				class="min-h-16 rounded-md border border-input bg-surface px-3 py-2 font-mono text-sm shadow-xs"
				value={extraArgs}
				onchange={(e) =>
					update({
						extraArgs: e.currentTarget.value
							.split('\n')
							.map((a) => a.trim())
							.filter((a) => a.length > 0)
					})}></textarea>
			<p class="text-xs text-muted-foreground">{t('agents.harness.extraArgsHelp')}</p>
			<IssueList
				issues={errors.filter((e) => e.field.startsWith('harness.externalCli.extraArgs'))}
			/>
		</div>

		{#if cli.auth === 'Account'}
			{#if account}
				<AccountSummary {account} />
			{/if}
		{:else}
			<CliTermsNotice {agentId} saved={savedExternal} />
		{/if}

		{#if cli.auth === 'Account'}
			<!-- The account's card holds its status and sign-in; the agent needs none of its own. -->
		{:else if savedExternal}
			<CliStatusCard {agentId} />
		{:else}
			<p class="text-xs text-muted-foreground">{t('agents.harness.statusAfterSave')}</p>
		{/if}
	{/if}
</div>

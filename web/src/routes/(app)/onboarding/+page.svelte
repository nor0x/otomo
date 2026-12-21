<script lang="ts">
	import { Check, Plus, SquareTerminal } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto, invalidateAll } from '$app/navigation';
	import {
		createAgent,
		listTemplates,
		queryKeys as agentKeys,
		type AgentTemplate
	} from '#lib/api/agents.ts';
	import { connectionStatus, listProviders, queryKeys } from '#lib/api/providers.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import EngineStatus from '#lib/components/sandbox/engine-status.svelte';
	import ProviderDialog from '#lib/components/providers/provider-dialog.svelte';
	import AddAccountDialog from '#lib/components/cli-accounts/add-account-dialog.svelte';
	import { listAccounts, queryKeys as accountKeys } from '#lib/api/cli-accounts.ts';
	import type { ExternalCliKind } from '#lib/api/external-cli.ts';
	import StatusDot from '#lib/components/providers/status-dot.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import type { PageProps } from './$types';

	// Onboarding (spec 19 §6.4): model provider → sandbox check → first agent → its chat.
	// Opened after setup and from Settings; every step can be skipped.

	let { data }: PageProps = $props();

	const steps: { label: MessageKey }[] = [
		{ label: 'onboarding.step.provider' },
		{ label: 'onboarding.step.sandbox' },
		{ label: 'onboarding.step.agent' }
	];
	let step = $state(0);

	const queryClient = useQueryClient();
	const providers = createQuery(() => ({ queryKey: queryKeys.providers, queryFn: listProviders }));
	const templates = createQuery(() => ({
		queryKey: agentKeys.templates,
		queryFn: listTemplates
	}));

	let providerOpen = $state(false);
	let accountOpen = $state(false);
	let accountCli = $state<ExternalCliKind>('ClaudeCode');
	const accounts = createQuery(() => ({ queryKey: accountKeys.accounts, queryFn: listAccounts }));

	function connect(cli: ExternalCliKind) {
		accountCli = cli;
		accountOpen = true;
	}
	const hasWorkingProvider = $derived(
		(providers.data ?? []).some((c) => c.enabled && connectionStatus(c) === 'ok')
	);

	const sandbox = $derived(data.meta?.features.sandbox ?? 'unavailable');

	// A step is checked off only when its goal is met, not when it was skipped.
	const done = $derived([hasWorkingProvider, sandbox === 'available', false]);

	let chosen = $state<AgentTemplate | null>(null);
	let name = $state('');
	let error = $state('');
	let busy = $state(false);

	function choose(template: AgentTemplate) {
		chosen = template;
		name = template.name;
		error = '';
	}

	async function create(event: SubmitEvent) {
		event.preventDefault();
		if (!chosen) return;
		busy = true;
		error = '';
		try {
			const { agent } = await createAgent({ name: name.trim(), templateKey: chosen.key });
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
			await goto(`/agents/${agent.id}`);
		} catch (e) {
			error = e instanceof Error ? e.message : String(e);
		} finally {
			busy = false;
		}
	}
</script>

<PageHeader title={t('onboarding.title')} />

<div class="mx-auto flex max-w-3xl flex-col gap-6 p-4 sm:p-6" data-testid="onboarding">
	<div class="flex flex-col gap-1">
		<h2 class="text-lg font-semibold">{t('onboarding.heading')}</h2>
		<p class="text-sm text-muted-foreground">{t('onboarding.intro')}</p>
	</div>

	<ol class="flex flex-wrap gap-2" aria-label={t('onboarding.steps')}>
		{#each steps as item, index (item.label)}
			<li>
				<button
					type="button"
					class={cn(
						'flex items-center gap-2 rounded-full border px-3 py-1 text-sm',
						index === step && 'border-primary bg-accent font-medium text-accent-foreground',
						index !== step && 'text-muted-foreground hover:bg-muted'
					)}
					aria-current={index === step ? 'step' : undefined}
					onclick={() => (step = index)}
				>
					<span
						class={cn(
							'flex size-5 items-center justify-center rounded-full text-xs',
							done[index] ? 'bg-status-ok text-white' : 'bg-muted'
						)}
					>
						{#if done[index]}<Check class="size-3" />{:else}{index + 1}{/if}
					</span>
					{t(item.label)}
				</button>
			</li>
		{/each}
	</ol>

	<Card class="flex flex-col gap-4 p-5" data-testid="onboarding-step" data-step={step + 1}>
		{#if step === 0}
			<h3 class="font-semibold">{t('onboarding.provider.title')}</h3>
			<p class="text-sm text-muted-foreground">{t('onboarding.provider.body')}</p>
			{#if providers.data?.length}
				<ul class="flex flex-col divide-y rounded-md border" data-testid="onboarding-providers">
					{#each providers.data as connection (connection.id)}
						<li class="flex items-center gap-2 px-3 py-2 text-sm">
							<StatusDot {connection} />
							<span class="truncate">{connection.name}</span>
						</li>
					{/each}
				</ul>
			{/if}
			<div class="flex flex-wrap items-center gap-2">
				<Button
					variant={hasWorkingProvider ? 'outline' : 'default'}
					onclick={() => (providerOpen = true)}
				>
					<Plus />{t('onboarding.provider.add')}
				</Button>
				{#each ['ClaudeCode', 'Codex'] as const as cli (cli)}
					<Button
						variant="outline"
						onclick={() => connect(cli)}
						data-testid="onboarding-connect-{cli}"
					>
						<SquareTerminal />{t(`cliAccounts.connect.${cli}`)}
					</Button>
				{/each}
				{#if !hasWorkingProvider}
					<span class="text-xs text-muted-foreground">{t('onboarding.provider.later')}</span>
				{/if}
			</div>
			{#if accounts.data?.length}
				<ul class="flex flex-col divide-y rounded-md border" data-testid="onboarding-accounts">
					{#each accounts.data as account (account.id)}
						<li class="flex items-center gap-2 px-3 py-2 text-sm">
							<SquareTerminal class="size-4 shrink-0 text-muted-foreground" />
							<span class="flex-1 truncate">{account.name}</span>
							<span class="text-xs text-muted-foreground">
								{t(
									`cliAccounts.status.${account.status === 'SignedIn' ? 'signedIn' : account.status === 'Expired' ? 'expired' : account.status === 'Error' ? 'error' : 'notSignedIn'}`
								)}
							</span>
						</li>
					{/each}
				</ul>
				<p class="text-xs text-muted-foreground">{t('onboarding.provider.accountsHelp')}</p>
			{/if}
		{:else if step === 1}
			<h3 class="font-semibold">{t('onboarding.sandbox.title')}</h3>
			<p class="text-sm text-muted-foreground">{t('onboarding.sandbox.body')}</p>
			<EngineStatus status={sandbox} onchecked={() => invalidateAll()} />
		{:else}
			<h3 class="font-semibold">{t('onboarding.agent.title')}</h3>
			<p class="text-sm text-muted-foreground">{t('onboarding.agent.body')}</p>
			{#if templates.isError}
				<p role="alert" class="text-sm text-destructive">{templates.error?.message}</p>
			{/if}
			<ul
				class="grid gap-2 sm:grid-cols-2"
				role="radiogroup"
				aria-label={t('onboarding.agent.templates')}
			>
				{#each templates.data ?? [] as template (template.key)}
					<li>
						<button
							type="button"
							role="radio"
							aria-checked={chosen?.key === template.key}
							class={cn(
								'flex h-full w-full items-start gap-3 rounded-md border p-3 text-left hover:bg-muted/40',
								chosen?.key === template.key && 'border-primary ring-1 ring-primary'
							)}
							onclick={() => choose(template)}
							data-testid="onboarding-template-{template.key}"
						>
							<AgentAvatar seed={template.appearance.avatarSeed} size={28} />
							<span class="flex flex-col gap-0.5">
								<span class="text-sm font-medium">{template.name}</span>
								<span class="line-clamp-2 text-xs text-muted-foreground">
									{template.description}
								</span>
								{#if template.requirements.needsSandbox && sandbox !== 'available'}
									<span class="text-xs text-status-waiting">
										{t('agents.gallery.needsSandbox')}
									</span>
								{/if}
							</span>
						</button>
					</li>
				{/each}
			</ul>
			{#if chosen}
				<form class="flex flex-col gap-3" onsubmit={create}>
					<FormField
						id="onboarding-agent-name"
						label={t('agents.gallery.nameLabel')}
						bind:value={name}
						required
						maxlength={100}
					/>
					{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
					<div>
						<Button type="submit" disabled={busy || !name.trim()}>
							{t('onboarding.agent.create')}
						</Button>
					</div>
				</form>
			{/if}
		{/if}
	</Card>

	<div class="flex items-center justify-between gap-2">
		<Button variant="ghost" href="/">{t('onboarding.skip')}</Button>
		<div class="flex gap-2">
			{#if step > 0}
				<Button variant="outline" onclick={() => step--}>{t('onboarding.back')}</Button>
			{/if}
			{#if step < steps.length - 1}
				<Button onclick={() => step++}>{t('onboarding.next')}</Button>
			{/if}
		</div>
	</div>
</div>

<ProviderDialog bind:open={providerOpen} />
<AddAccountDialog bind:open={accountOpen} cli={accountCli} />

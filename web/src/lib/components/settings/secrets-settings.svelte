<script lang="ts">
	import {
		Eye,
		EyeOff,
		KeyRound,
		MoreHorizontal,
		Pencil,
		Plus,
		RefreshCw,
		Trash2
	} from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		SecretInUseError,
		createSecret,
		deleteSecret,
		getSecret,
		listSecrets,
		secretKinds,
		secretQueryKeys,
		updateSecret,
		usageHref,
		type SecretDto,
		type SecretKind,
		type SecretUsage
	} from '#lib/api/secrets.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { ago } from '#lib/i18n/format.ts';

	// Settings → Secrets (spec 20 §5, §6, ST-07): every secret's metadata with "used by" chips; create (value with
	// show/hide), rotate the value, edit the description, delete. Values are write-only: this page never sees one
	// after it was typed, and a secret in use cannot be deleted (the server answers 409 with where it is used).

	const queryClient = useQueryClient();
	const secrets = createQuery(() => ({ queryKey: secretQueryKeys.all, queryFn: listSecrets }));

	const select = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';
	const usageLabels: Record<string, MessageKey> = {
		providerConnection: 'secrets.usage.providerConnection',
		mcpServer: 'secrets.usage.mcpServer',
		sandboxTemplate: 'secrets.usage.sandboxTemplate',
		notificationChannel: 'secrets.usage.notificationChannel',
		agent: 'secrets.usage.agent'
	};
	const kindLabels: Record<SecretKind, MessageKey> = {
		ApiKey: 'secrets.kind.ApiKey',
		Token: 'secrets.kind.Token',
		Password: 'secrets.kind.Password',
		OAuthToken: 'secrets.kind.OAuthToken',
		Generic: 'secrets.kind.Generic'
	};

	/** create: name, kind, value, description · rotate: new value · describe: description. */
	type Mode = 'create' | 'rotate' | 'describe';
	let mode = $state<Mode | null>(null);
	let target = $state<SecretDto | null>(null);
	let name = $state('');
	let kind = $state<SecretKind>('ApiKey');
	let value = $state('');
	let description = $state('');
	let reveal = $state(false);
	let error = $state('');
	let busy = $state(false);

	let deleting = $state<SecretDto | null>(null);
	let blockedBy = $state<SecretUsage[]>([]);

	const valid = $derived(
		mode === 'create'
			? !!name.trim() && value.length > 0
			: mode === 'rotate'
				? value.length > 0
				: mode === 'describe'
	);
	const dialogTitle = $derived(
		mode === 'create'
			? t('secrets.new')
			: mode === 'rotate'
				? t('secrets.rotateTitle', { name: target?.name ?? '' })
				: t('secrets.describeTitle', { name: target?.name ?? '' })
	);

	function open(next: Mode, secret: SecretDto | null = null) {
		target = secret;
		name = '';
		kind = 'ApiKey';
		value = '';
		description = secret?.description ?? '';
		reveal = false;
		error = '';
		mode = next;
	}

	function close() {
		mode = null;
		value = ''; // never keep a typed value around longer than needed
	}

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : t('settings.saveFailed');
	}

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: secretQueryKeys.all });
	}

	async function save(event: SubmitEvent) {
		event.preventDefault();
		if (!valid || !mode) return;
		busy = true;
		error = '';
		try {
			if (mode === 'create') {
				const created = await createSecret({
					name: name.trim(),
					value,
					kind,
					description: description.trim() || null
				});
				toast.success(t('secrets.created', { name: created.secret.name }));
			} else if (target) {
				const current = await getSecret(target.id);
				await updateSecret(
					target.id,
					current.etag,
					mode === 'rotate' ? { value } : { description: description.trim() }
				);
				toast.success(
					mode === 'rotate'
						? t('secrets.rotated', { name: target.name })
						: t('secrets.described', { name: target.name })
				);
			}
			close();
			await refresh();
		} catch (e) {
			error = message(e);
		} finally {
			busy = false;
		}
	}

	function askDelete(secret: SecretDto) {
		deleting = secret;
		blockedBy = secret.usedBy;
	}

	async function remove() {
		const secret = deleting;
		if (!secret) return;
		busy = true;
		try {
			const current = await getSecret(secret.id);
			await deleteSecret(secret.id, current.etag);
			deleting = null;
			toast.success(t('secrets.deleted', { name: secret.name }));
			await refresh();
		} catch (e) {
			if (e instanceof SecretInUseError) blockedBy = e.usedBy;
			else toast.error(message(e));
			await refresh();
		} finally {
			busy = false;
		}
	}
</script>

{#snippet usages(list: SecretUsage[])}
	<ul class="flex flex-wrap gap-1" aria-label={t('secrets.usedBy')}>
		{#each list as usage (`${usage.kind}:${usage.id}`)}
			<li>
				<a
					href={usageHref(usage)}
					class="inline-flex max-w-56 items-center gap-1 truncate rounded-full border px-2 py-0.5 text-xs hover:bg-muted"
					data-testid="secret-usage"
				>
					<span class="text-muted-foreground">
						{t(usageLabels[usage.kind] ?? 'secrets.usage.other')}
					</span>
					<span class="truncate font-medium">{usage.name}</span>
				</a>
			</li>
		{/each}
	</ul>
{/snippet}

<Card class="flex flex-col gap-4 p-5" data-testid="secrets-settings">
	<div class="flex flex-wrap items-start justify-between gap-3">
		<div class="flex min-w-0 flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.secrets')}</h2>
			<p class="text-sm text-muted-foreground">{t('secrets.body')}</p>
		</div>
		<Button size="sm" onclick={() => open('create')} data-testid="secret-new">
			<Plus />{t('secrets.new')}
		</Button>
	</div>

	{#if secrets.isError}
		<p role="alert" class="text-sm text-destructive">{secrets.error?.message}</p>
	{:else if secrets.data && secrets.data.length === 0}
		<EmptyState icon={KeyRound} title={t('secrets.emptyTitle')} body={t('secrets.emptyBody')} />
	{:else if secrets.data}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each secrets.data as secret (secret.id)}
				<li
					class="flex items-start gap-3 px-3 py-3"
					data-testid="secret-row"
					data-name={secret.name}
				>
					<div class="flex min-w-0 flex-1 flex-col gap-1.5">
						<div class="flex flex-wrap items-center gap-x-2 gap-y-1">
							<span class="font-medium break-all">{secret.name}</span>
							<Badge>{t(kindLabels[secret.kind])}</Badge>
							<span class="font-mono text-xs text-muted-foreground" data-testid="secret-hint">
								{secret.hint ? `••••${secret.hint}` : '••••'}
							</span>
						</div>
						{#if secret.description}
							<p class="text-sm text-muted-foreground">{secret.description}</p>
						{/if}
						{#if secret.usedBy.length}
							{@render usages(secret.usedBy)}
						{:else}
							<p class="text-xs text-muted-foreground">{t('secrets.unused')}</p>
						{/if}
						<p class="text-xs text-muted-foreground">
							{secret.lastUsedAt
								? t('secrets.lastUsed', { when: ago(secret.lastUsedAt) })
								: t('secrets.neverUsed')}
						</p>
					</div>
					<Menu
						items={[
							{
								label: t('secrets.rotate'),
								icon: RefreshCw,
								onselect: () => open('rotate', secret)
							},
							{
								label: t('secrets.describe'),
								icon: Pencil,
								onselect: () => open('describe', secret)
							},
							{
								label: t('secrets.delete'),
								icon: Trash2,
								destructive: true,
								onselect: () => askDelete(secret)
							}
						]}
					>
						{#snippet trigger({ props })}
							<Button
								{...props}
								variant="ghost"
								size="icon"
								aria-label={t('secrets.actionsOf', { name: secret.name })}
								data-testid="secret-menu"
							>
								<MoreHorizontal />
							</Button>
						{/snippet}
					</Menu>
				</li>
			{/each}
		</ul>
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</Card>

<Dialog
	bind:open={() => mode !== null, (v) => !v && close()}
	title={dialogTitle}
	class="max-h-[85vh] overflow-y-auto p-5"
>
	<h2 class="mb-4 text-base font-semibold">{dialogTitle}</h2>
	<form class="flex flex-col gap-4" onsubmit={save} data-testid="secret-editor">
		{#if mode === 'create'}
			<div class="flex flex-col gap-1.5">
				<Label for="secret-name">{t('secrets.name')}</Label>
				<Input id="secret-name" bind:value={name} maxlength={100} autocomplete="off" />
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="secret-kind">{t('secrets.kind')}</Label>
				<select id="secret-kind" class={select} bind:value={kind}>
					{#each secretKinds as k (k)}
						<option value={k}>{t(kindLabels[k])}</option>
					{/each}
				</select>
			</div>
		{/if}
		{#if mode === 'create' || mode === 'rotate'}
			<div class="flex flex-col gap-1.5">
				<Label for="secret-value">
					{mode === 'rotate' ? t('secrets.newValue') : t('secrets.value')}
				</Label>
				<div class="flex items-center gap-1">
					<Input
						id="secret-value"
						type={reveal ? 'text' : 'password'}
						bind:value
						maxlength={16384}
						autocomplete="off"
						spellcheck={false}
						class="font-mono"
					/>
					<Button
						variant="ghost"
						size="icon"
						aria-label={reveal ? t('secrets.hideValue') : t('secrets.showValue')}
						aria-pressed={reveal}
						onclick={() => (reveal = !reveal)}
						data-testid="secret-reveal"
					>
						{#if reveal}<EyeOff />{:else}<Eye />{/if}
					</Button>
				</div>
				<p class="text-xs text-muted-foreground">
					{mode === 'rotate' ? t('secrets.rotateHelp') : t('secrets.valueHelp')}
				</p>
			</div>
		{/if}
		{#if mode === 'create' || mode === 'describe'}
			<div class="flex flex-col gap-1.5">
				<Label for="secret-description">{t('secrets.description')}</Label>
				<Input id="secret-description" bind:value={description} maxlength={500} />
			</div>
		{/if}
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={close}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={!valid || busy} data-testid="secret-save">
				{mode === 'rotate' ? t('secrets.rotate') : t('secrets.save')}
			</Button>
		</div>
	</form>
</Dialog>

<Dialog
	bind:open={() => deleting !== null, (v) => !v && (deleting = null)}
	title={t('secrets.deleteTitle', { name: deleting?.name ?? '' })}
	class="p-5"
>
	<div class="flex flex-col gap-3" data-testid="secret-delete-dialog">
		<h2 class="text-base font-semibold">
			{t('secrets.deleteTitle', { name: deleting?.name ?? '' })}
		</h2>
		{#if blockedBy.length}
			<p class="text-sm" role="alert">{t('secrets.inUse')}</p>
			{@render usages(blockedBy)}
		{:else}
			<p class="text-sm text-muted-foreground">{t('secrets.deleteBody')}</p>
		{/if}
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (deleting = null)}>
				{blockedBy.length ? t('common.close') : t('common.cancel')}
			</Button>
			{#if !blockedBy.length}
				<Button
					variant="destructive"
					disabled={busy}
					onclick={remove}
					data-testid="secret-delete-confirm"
				>
					{t('secrets.delete')}
				</Button>
			{/if}
		</div>
	</div>
</Dialog>

<script lang="ts">
	import { onMount } from 'svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		listPasskeys,
		passkeyCreationOptions,
		passkeyQueryKeys,
		registerPasskey,
		removePasskey,
		renamePasskey,
		type Passkey
	} from '#lib/api/passkeys.ts';
	import FormField from '#lib/components/common/form-field.svelte';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { formatDate } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import type {
		NativeBridge,
		PasskeyCredentialJson,
		PasskeyOptionsJson
	} from '#lib/native/bridge.ts';
	import { getBridge } from '#lib/native/index.ts';
	import ConfirmPasswordForm from './confirm-password-form.svelte';

	/**
	 * Settings → Sign-in & passkeys (spec 03 API-11, D57): the owner's passkeys with their names and dates; add one in a
	 * browser that can (the password first when the last one is older than 10 minutes), rename, and remove (also behind
	 * the password). The native apps sign in with their device token: they list and manage passkeys but add none.
	 */
	let {
		bridge = getBridge(),
		list = listPasskeys,
		creationOptions = passkeyCreationOptions,
		register = registerPasskey,
		rename = renamePasskey,
		remove = removePasskey,
		confirm
	}: {
		bridge?: Pick<NativeBridge, 'isNative' | 'passkeysSupported' | 'createPasskey'>;
		list?: () => Promise<Passkey[]>;
		creationOptions?: () => Promise<PasskeyOptionsJson>;
		register?: (credential: PasskeyCredentialJson, name: string) => Promise<Passkey>;
		rename?: (id: string, name: string) => Promise<Passkey>;
		remove?: (id: string) => Promise<void>;
		confirm?: (password: string) => Promise<unknown>;
	} = $props();

	const queryClient = useQueryClient();
	const passkeys = createQuery(() => ({ queryKey: passkeyQueryKeys.all, queryFn: list }));

	let supported = $state(false);
	onMount(async () => {
		supported = await bridge.passkeysSupported().catch(() => false);
	});

	type Action =
		{ kind: 'add' } | { kind: 'rename'; passkey: Passkey } | { kind: 'remove'; passkey: Passkey };
	let action = $state<Action | null>(null);
	let name = $state('');
	let needsPassword = $state(false);
	let busy = $state(false);
	let error = $state('');
	/** The creation options of an open "Add" dialog: fetched first, so the click on "Add" goes straight to the browser. */
	let options: PasskeyOptionsJson | null = null;

	function reason(e: unknown): string {
		if (e instanceof ApiError) return e.detail ?? e.title;
		const errorName = (e as { name?: unknown } | null)?.name;
		return errorName === 'InvalidStateError' ? t('passkeys.alreadyOnDevice') : t('passkeys.failed');
	}

	/** Runs `step`; a missing fresh authentication shows the password form, which calls `confirmed` once accepted. */
	async function guarded(step: () => Promise<void>) {
		busy = true;
		error = '';
		try {
			await step();
		} catch (e) {
			if (e instanceof ApiError && e.errorCode === 'reauthentication_required')
				needsPassword = true;
			else error = reason(e);
		} finally {
			busy = false;
		}
	}

	async function loadOptions() {
		options = null;
		await guarded(async () => {
			options = await creationOptions();
		});
	}

	function open(next: Action) {
		action = next;
		name = next.kind === 'rename' ? next.passkey.name : '';
		needsPassword = false;
		error = '';
		if (next.kind === 'add') void loadOptions();
	}

	async function finish(message: string) {
		action = null;
		toast.success(message);
		await queryClient.invalidateQueries({ queryKey: passkeyQueryKeys.all });
	}

	async function add() {
		const ready = options;
		if (!ready) return loadOptions();
		await guarded(async () => {
			const credential = await bridge.createPasskey(ready);
			if (!credential) {
				error = t('passkeys.cancelled');
				return;
			}
			try {
				const added = await register(credential, name);
				await finish(t('passkeys.added', { name: added.name }));
			} catch (e) {
				// The ceremony is over either way: the next try needs new options.
				options = null;
				void creationOptions().then(
					(o) => (options = o),
					() => {}
				);
				throw e;
			}
		});
	}

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		const current = action;
		if (current?.kind === 'add') return add();
		if (current?.kind === 'rename') {
			if (!name.trim()) return;
			return guarded(async () => {
				const renamed = await rename(current.passkey.id, name.trim());
				await finish(t('passkeys.renamed', { name: renamed.name }));
			});
		}
		if (current?.kind === 'remove') {
			return guarded(async () => {
				await remove(current.passkey.id);
				await finish(t('passkeys.removed', { name: current.passkey.name }));
			});
		}
	}

	async function confirmed() {
		needsPassword = false;
		const current = action;
		if (current?.kind === 'add') await loadOptions();
		else if (current?.kind === 'remove') {
			await guarded(async () => {
				await remove(current.passkey.id);
				await finish(t('passkeys.removed', { name: current.passkey.name }));
			});
		}
	}

	const title = $derived(
		action?.kind === 'add'
			? t('passkeys.addTitle')
			: action?.kind === 'rename'
				? t('passkeys.renameTitle', { name: action.passkey.name })
				: action?.kind === 'remove'
					? t('passkeys.removeTitle', { name: action.passkey.name })
					: ''
	);
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="passkeys-settings">
	<div class="flex flex-wrap items-start justify-between gap-3">
		<div class="flex max-w-prose flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.signIn')}</h2>
			<p class="text-sm text-muted-foreground">{t('passkeys.body')}</p>
		</div>
		{#if supported}
			<Button onclick={() => open({ kind: 'add' })} data-testid="passkeys-add">
				{t('passkeys.add')}
			</Button>
		{/if}
	</div>

	{#if !supported}
		<p class="rounded-md border bg-muted p-3 text-sm" data-testid="passkeys-unsupported">
			{bridge.isNative ? t('passkeys.nativeApp') : t('passkeys.unsupported')}
		</p>
	{/if}

	{#if passkeys.isPending}
		<p class="text-sm text-muted-foreground" role="status">{t('common.loading')}</p>
	{:else if passkeys.isError}
		<p class="text-sm text-destructive" role="alert">{t('passkeys.loadFailed')}</p>
	{:else if passkeys.data.length === 0}
		<p class="text-sm text-muted-foreground" data-testid="passkeys-empty">{t('passkeys.empty')}</p>
	{:else}
		<ul class="divide-y" aria-label={t('passkeys.list')} data-testid="passkeys-list">
			{#each passkeys.data as passkey (passkey.id)}
				<li class="flex flex-wrap items-center gap-x-3 gap-y-1 py-3" data-testid="passkey-row">
					<div class="flex min-w-0 flex-1 flex-col gap-0.5">
						<div class="flex items-center gap-2">
							<span class="truncate font-medium" data-testid="passkey-name">{passkey.name}</span>
							{#if passkey.isBackedUp}
								<Badge class="bg-muted text-foreground">{t('passkeys.synced')}</Badge>
							{/if}
						</div>
						<span class="text-xs text-muted-foreground">
							{t('passkeys.created', { date: formatDate(passkey.createdAt) })}
						</span>
					</div>
					<div class="flex gap-2">
						<Button
							variant="outline"
							size="sm"
							onclick={() => open({ kind: 'rename', passkey })}
							aria-label={t('passkeys.renameNamed', { name: passkey.name })}
							data-testid="passkey-rename"
						>
							{t('passkeys.rename')}
						</Button>
						<Button
							variant="outline"
							size="sm"
							onclick={() => open({ kind: 'remove', passkey })}
							aria-label={t('passkeys.removeNamed', { name: passkey.name })}
							data-testid="passkey-remove"
						>
							{t('passkeys.remove')}
						</Button>
					</div>
				</li>
			{/each}
		</ul>
	{/if}
</Card>

<Dialog bind:open={() => action !== null, (v) => !v && (action = null)} {title} class="p-5">
	{#if needsPassword}
		<ConfirmPasswordForm
			id="passkey-reauth-password"
			reason={action?.kind === 'remove' ? t('passkeys.reauthRemove') : t('passkeys.reauthAdd')}
			{confirm}
			oncancel={() => (action = null)}
			onconfirmed={confirmed}
		/>
	{:else}
		<form class="flex flex-col gap-3" onsubmit={submit} data-testid="passkey-dialog">
			<h2 class="text-base font-semibold">{title}</h2>
			{#if action?.kind === 'remove'}
				<p class="text-sm text-muted-foreground">{t('passkeys.removeBody')}</p>
			{:else}
				{#if action?.kind === 'add'}
					<p class="text-sm text-muted-foreground">{t('passkeys.addBody')}</p>
				{/if}
				<FormField
					id="passkey-name"
					label={t('passkeys.name')}
					hint={action?.kind === 'add' ? t('passkeys.nameHint') : undefined}
					bind:value={name}
					maxlength={100}
					required={action?.kind === 'rename'}
				/>
			{/if}
			{#if error}<p class="text-sm text-destructive" role="alert">{error}</p>{/if}
			<div class="flex justify-end gap-2">
				<Button variant="outline" onclick={() => (action = null)}>{t('common.cancel')}</Button>
				<Button
					type="submit"
					variant={action?.kind === 'remove' ? 'destructive' : 'default'}
					disabled={busy}
					data-testid="passkey-submit"
				>
					{action?.kind === 'add'
						? t('passkeys.addSubmit')
						: action?.kind === 'rename'
							? t('passkeys.save')
							: t('passkeys.remove')}
				</Button>
			</div>
		</form>
	{/if}
</Dialog>

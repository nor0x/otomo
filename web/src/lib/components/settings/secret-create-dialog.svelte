<script lang="ts">
	import { Eye, EyeOff } from '@lucide/svelte';
	import { useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		createSecret,
		secretKinds,
		secretQueryKeys,
		type SecretDto,
		type SecretKind
	} from '#lib/api/secrets.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';

	// Settings → Secrets' create form, in place (spec 32 §7: "New secret…" in a secret picker). The typed value goes
	// only into the create request and is cleared when the dialog closes.

	let {
		open = $bindable(false),
		initialName = '',
		oncreated
	}: {
		open?: boolean;
		initialName?: string;
		oncreated: (secret: SecretDto) => void;
	} = $props();

	const queryClient = useQueryClient();
	const select = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';
	const kindLabels: Record<SecretKind, MessageKey> = {
		ApiKey: 'secrets.kind.ApiKey',
		Token: 'secrets.kind.Token',
		Password: 'secrets.kind.Password',
		OAuthToken: 'secrets.kind.OAuthToken',
		Generic: 'secrets.kind.Generic'
	};

	let name = $state('');
	let kind = $state<SecretKind>('Token');
	let value = $state('');
	let description = $state('');
	let reveal = $state(false);
	let error = $state('');
	let busy = $state(false);
	const valid = $derived(!!name.trim() && value.length > 0);

	$effect(() => {
		if (open) {
			name = initialName;
			kind = 'Token';
			value = '';
			description = '';
			reveal = false;
			error = '';
		} else {
			value = '';
		}
	});

	async function save(event: SubmitEvent) {
		event.preventDefault();
		if (!valid) return;
		busy = true;
		error = '';
		try {
			const created = await createSecret({
				name: name.trim(),
				value,
				kind,
				description: description.trim() || null
			});
			value = '';
			toast.success(t('secrets.created', { name: created.secret.name }));
			await queryClient.invalidateQueries({ queryKey: secretQueryKeys.all });
			oncreated(created.secret);
			open = false;
		} catch (e) {
			error = e instanceof ApiError ? (e.detail ?? e.title) : t('settings.saveFailed');
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('secrets.new')} class="max-h-[85vh] overflow-y-auto p-5">
	<h2 class="mb-4 text-base font-semibold">{t('secrets.new')}</h2>
	<form class="flex flex-col gap-4" onsubmit={save} data-testid="secret-create-dialog">
		<div class="flex flex-col gap-1.5">
			<Label for="new-secret-name">{t('secrets.name')}</Label>
			<Input id="new-secret-name" bind:value={name} maxlength={100} autocomplete="off" />
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="new-secret-kind">{t('secrets.kind')}</Label>
			<select id="new-secret-kind" class={select} bind:value={kind}>
				{#each secretKinds as k (k)}
					<option value={k}>{t(kindLabels[k])}</option>
				{/each}
			</select>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="new-secret-value">{t('secrets.value')}</Label>
			<div class="flex items-center gap-1">
				<Input
					id="new-secret-value"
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
				>
					{#if reveal}<EyeOff />{:else}<Eye />{/if}
				</Button>
			</div>
			<p class="text-xs text-muted-foreground">{t('secrets.valueHelp')}</p>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="new-secret-description">{t('secrets.description')}</Label>
			<Input id="new-secret-description" bind:value={description} maxlength={500} />
		</div>
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (open = false)}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={!valid || busy} data-testid="secret-create-save">
				{t('secrets.save')}
			</Button>
		</div>
	</form>
</Dialog>

<script lang="ts">
	import { confirmPassword } from '#lib/api/backup.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Fresh authentication (D35): the password again before a sensitive action. Calls `onconfirmed` once the server
	// accepted it; the action is then allowed for 10 minutes. Used by the dialog of the same name and inline where a
	// dialog is already open (pairing a device, D56).

	let {
		reason,
		id = 'reauth-password',
		confirm = confirmPassword,
		oncancel,
		onconfirmed
	}: {
		reason: string;
		id?: string;
		confirm?: (password: string) => Promise<unknown>;
		oncancel: () => void;
		onconfirmed: () => void | Promise<void>;
	} = $props();

	let password = $state('');
	let error = $state('');
	let busy = $state(false);

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		if (!password) return;
		busy = true;
		error = '';
		try {
			await confirm(password);
			password = '';
			await onconfirmed();
		} catch (e) {
			error =
				e instanceof ApiError && e.errorCode === 'invalid_credentials'
					? t('reauth.wrong')
					: e instanceof ApiError
						? (e.detail ?? e.title)
						: t('reauth.failed');
		} finally {
			busy = false;
		}
	}
</script>

<form class="flex flex-col gap-4" onsubmit={submit} data-testid="reauth-dialog">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('reauth.title')}</h2>
		<p class="text-sm text-muted-foreground">{reason}</p>
	</div>
	<div class="flex flex-col gap-1.5">
		<Label for={id}>{t('reauth.password')}</Label>
		<Input
			{id}
			type="password"
			autocomplete="current-password"
			bind:value={password}
			aria-invalid={!!error}
		/>
		{#if error}<p role="alert" class="text-xs text-destructive">{error}</p>{/if}
	</div>
	<div class="flex justify-end gap-2">
		<Button variant="outline" onclick={oncancel}>{t('common.cancel')}</Button>
		<Button type="submit" disabled={!password || busy} data-testid="reauth-submit">
			{t('reauth.continue')}
		</Button>
	</div>
</form>

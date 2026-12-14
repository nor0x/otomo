<script lang="ts">
	import { confirmPassword } from '#lib/api/backup.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Fresh authentication (D35): asks for the password before a sensitive action (a backup download) and calls
	// `onconfirmed` once the server accepted it; the action is then allowed for 10 minutes.

	let {
		open = $bindable(false),
		reason,
		onconfirmed
	}: { open?: boolean; reason: string; onconfirmed: () => void | Promise<void> } = $props();

	let password = $state('');
	let error = $state('');
	let busy = $state(false);

	$effect(() => {
		if (open) {
			password = '';
			error = '';
		}
	});

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		if (!password) return;
		busy = true;
		error = '';
		try {
			await confirmPassword(password);
			password = '';
			open = false;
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

<Dialog bind:open title={t('reauth.title')} description={reason} class="p-5">
	<form class="flex flex-col gap-4" onsubmit={submit} data-testid="reauth-dialog">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('reauth.title')}</h2>
			<p class="text-sm text-muted-foreground">{reason}</p>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="reauth-password">{t('reauth.password')}</Label>
			<Input
				id="reauth-password"
				type="password"
				autocomplete="current-password"
				bind:value={password}
				aria-invalid={!!error}
			/>
			{#if error}<p role="alert" class="text-xs text-destructive">{error}</p>{/if}
		</div>
		<div class="flex justify-end gap-2">
			<Button variant="outline" onclick={() => (open = false)}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={!password || busy} data-testid="reauth-submit">
				{t('reauth.continue')}
			</Button>
		</div>
	</form>
</Dialog>

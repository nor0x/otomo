<script lang="ts">
	import { goto } from '$app/navigation';
	import { api, unwrap } from '#lib/api/client.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import { t } from '#lib/i18n/t.ts';
	import type { PageProps } from './$types';

	let { data }: PageProps = $props();

	let displayName = $state('');
	let email = $state('');
	let password = $state('');
	let passwordRepeat = $state('');
	let setupToken = $state('');
	let busy = $state(false);
	let message = $state('');
	let errors = $state<Record<string, string[]>>({});

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		message = '';
		errors = {};
		if (password !== passwordRepeat) {
			errors = { passwordRepeat: [t('setup.passwordMismatch')] };
			return;
		}
		busy = true;
		try {
			await unwrap(
				api.POST('/api/setup', {
					body: { displayName, email, password },
					headers: setupToken ? { 'X-Otomo-Setup-Token': setupToken } : {}
				})
			);
			// A new workspace starts with the onboarding wizard (spec 19 §6.4).
			await goto('/onboarding', { invalidateAll: true });
		} catch (e) {
			const error = e instanceof ApiError ? e : null;
			errors = error?.errors ?? {};
			message = Object.keys(errors).length ? '' : (error?.message ?? String(e));
		} finally {
			busy = false;
		}
	}
</script>

<svelte:head><title>{t('setup.title')}</title></svelte:head>

<Card class="p-6">
	<h1 class="text-xl font-semibold">{t('setup.title')}</h1>
	<p class="mt-1 mb-6 text-sm text-muted-foreground">{t('setup.subtitle')}</p>
	<form class="flex flex-col gap-4" onsubmit={submit}>
		<FormField
			id="displayName"
			label={t('setup.displayName')}
			bind:value={displayName}
			errors={errors.displayName}
			autocomplete="name"
			required
		/>
		<FormField
			id="email"
			type="email"
			label={t('setup.email')}
			bind:value={email}
			errors={errors.email}
			autocomplete="email"
			required
		/>
		<FormField
			id="password"
			type="password"
			label={t('setup.password')}
			hint={t('setup.passwordHint')}
			bind:value={password}
			errors={errors.password}
			autocomplete="new-password"
			minlength={8}
			required
		/>
		<FormField
			id="passwordRepeat"
			type="password"
			label={t('setup.passwordRepeat')}
			bind:value={passwordRepeat}
			errors={errors.passwordRepeat}
			autocomplete="new-password"
			required
		/>
		{#if data.meta?.setupTokenRequired}
			<FormField
				id="setupToken"
				label={t('setup.setupToken')}
				hint={t('setup.setupTokenHint')}
				bind:value={setupToken}
				autocomplete="off"
				required
			/>
		{/if}
		{#if message}<p class="text-sm text-destructive" role="alert">{message}</p>{/if}
		<Button type="submit" disabled={busy}>{t('setup.submit')}</Button>
	</form>
</Card>

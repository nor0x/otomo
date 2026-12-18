<script lang="ts">
	import { onMount } from 'svelte';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import { api, unwrap } from '#lib/api/client.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import { signInWithPasskey } from '#lib/api/passkeys.ts';
	import { getBridge } from '#lib/native/index.ts';
	import { safeNext } from '#lib/session-guard.ts';
	import { t } from '#lib/i18n/t.ts';

	let email = $state('');
	let password = $state('');
	let rememberMe = $state(true);
	let busy = $state(false);
	let message = $state('');
	/** Whether this browser can sign in with a passkey (spec 03 API-11, D57); never in the native apps. */
	let passkeys = $state(false);

	onMount(async () => {
		passkeys = await getBridge()
			.passkeysSupported()
			.catch(() => false);
	});

	const done = () => goto(safeNext(page.url.searchParams.get('next')), { invalidateAll: true });

	async function passkey() {
		busy = true;
		message = '';
		try {
			if (await signInWithPasskey(getBridge(), rememberMe)) await done();
		} catch (e) {
			message = e instanceof ApiError ? e.message : t('login.passkeyFailed');
		} finally {
			busy = false;
		}
	}

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		busy = true;
		message = '';
		try {
			await unwrap(api.POST('/api/auth/login', { body: { email, password, rememberMe } }));
			await done();
		} catch (e) {
			message = e instanceof ApiError ? e.message : String(e);
		} finally {
			busy = false;
		}
	}
</script>

<svelte:head><title>{t('login.title')}</title></svelte:head>

<Card class="p-6">
	<h1 class="mb-6 text-xl font-semibold">{t('login.title')}</h1>
	<form class="flex flex-col gap-4" onsubmit={submit}>
		<FormField
			id="email"
			type="email"
			label={t('login.email')}
			bind:value={email}
			autocomplete="username"
			required
		/>
		<FormField
			id="password"
			type="password"
			label={t('login.password')}
			bind:value={password}
			autocomplete="current-password"
			required
		/>
		<label class="flex items-center gap-2 text-sm">
			<input type="checkbox" bind:checked={rememberMe} class="size-4 accent-[var(--primary)]" />
			{t('login.remember')}
		</label>
		{#if message}<p class="text-sm text-destructive" role="alert">{message}</p>{/if}
		<Button type="submit" disabled={busy}>{t('login.submit')}</Button>
	</form>
	{#if passkeys}
		<div class="my-4 flex items-center gap-3 text-xs text-muted-foreground" aria-hidden="true">
			<span class="h-px flex-1 bg-border"></span>{t('login.or')}<span class="h-px flex-1 bg-border"
			></span>
		</div>
		<Button
			variant="outline"
			class="w-full"
			disabled={busy}
			onclick={() => void passkey()}
			data-testid="login-passkey"
		>
			{t('login.passkey')}
		</Button>
	{/if}
</Card>

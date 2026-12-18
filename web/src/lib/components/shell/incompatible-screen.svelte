<script lang="ts">
	import type { Snippet } from 'svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import {
		CLIENT_API_VERSION,
		MIN_SERVER_API_VERSION,
		type Compatibility
	} from '#lib/api/compat.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import type { Platform } from '#lib/native/bridge.ts';

	/**
	 * `/incompatible` (spec 25 §6.4, D69): this SPA and its server speak API versions that do not fit. It says which side
	 * to update; the desktop apps show their Updates card (`appUpdate`), the native apps can switch servers.
	 */
	let {
		compat,
		host,
		serverVersion,
		apiVersion,
		minClientApiVersion,
		platform,
		appUpdate,
		onreload,
		onswitch
	}: {
		compat: Exclude<Compatibility, 'ok'>;
		host: string;
		serverVersion: string;
		apiVersion: number;
		minClientApiVersion: number;
		platform: Platform;
		appUpdate?: Snippet;
		onreload: () => void;
		onswitch: () => void;
	} = $props();

	const kind = $derived(
		platform === 'web' ? 'web' : platform === 'android' || platform === 'ios' ? 'mobile' : 'desktop'
	);

	const bodyKey = $derived.by((): MessageKey => {
		if (compat === 'serverTooOld')
			return kind === 'web' ? 'incompatible.serverTooOld.web' : 'incompatible.serverTooOld.app';
		return kind === 'web'
			? 'incompatible.appTooOld.web'
			: kind === 'mobile'
				? 'incompatible.appTooOld.mobile'
				: 'incompatible.appTooOld.desktop';
	});
</script>

<Card class="flex flex-col gap-4 p-6" data-testid="incompatible" data-compat={compat}>
	<h1 class="text-xl font-semibold">
		{compat === 'appTooOld'
			? t('incompatible.appTooOld.title')
			: t('incompatible.serverTooOld.title')}
	</h1>
	<p class="text-sm" data-testid="incompatible-body">{t(bodyKey, { host, serverVersion })}</p>
	<p class="text-xs text-muted-foreground" data-testid="incompatible-versions">
		{t('incompatible.versions', {
			serverVersion,
			apiVersion: String(apiVersion),
			minClient: String(minClientApiVersion),
			client: String(CLIENT_API_VERSION),
			minServer: String(MIN_SERVER_API_VERSION)
		})}
	</p>
	{#if compat === 'appTooOld' && kind === 'desktop' && appUpdate}
		{@render appUpdate()}
	{/if}
	<div class="flex flex-wrap gap-2">
		{#if kind === 'web'}
			<Button onclick={onreload} data-testid="incompatible-reload">
				{t('incompatible.reload')}
			</Button>
		{:else}
			<Button variant="outline" onclick={onswitch} data-testid="incompatible-switch">
				{t('incompatible.switch')}
			</Button>
		{/if}
	</div>
</Card>

<script lang="ts">
	import { ExternalLink, RefreshCw } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { listPorts, previewUrl, queryKeys } from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Listening ports with "Open preview" (spec 09 §6.7, §7). Previews are untrusted apps: the server serves them with
	// `Content-Security-Policy: sandbox …`, and the UI opens them in a new tab without an opener.

	let { sandboxId }: { sandboxId: string } = $props();

	const ports = createQuery(() => ({
		queryKey: queryKeys.ports(sandboxId),
		queryFn: () => listPorts(sandboxId),
		refetchInterval: 5000
	}));
</script>

<div class="flex flex-col gap-2" data-testid="ports">
	<div class="flex items-center justify-between">
		<p class="text-sm text-muted-foreground">{t('sandbox.ports.body')}</p>
		<Button
			variant="ghost"
			size="icon"
			aria-label={t('sandbox.ports.refresh')}
			onclick={() => void ports.refetch()}
		>
			<RefreshCw class={cn(ports.isFetching && 'animate-spin')} />
		</Button>
	</div>
	{#if ports.isError}
		<p role="alert" class="text-sm text-destructive">
			{ports.error instanceof ApiError ? ports.error.title : ports.error?.message}
		</p>
	{:else if ports.isPending}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each ports.data as port (port.port)}
				<li class="flex items-center gap-3 px-3 py-2 text-sm">
					<span class="font-mono font-medium">{port.port}</span>
					<span class="min-w-0 flex-1 truncate text-muted-foreground">{port.process ?? ''}</span>
					<Button
						size="sm"
						variant="outline"
						href={previewUrl(port)}
						target="_blank"
						rel="noopener noreferrer"
					>
						<ExternalLink />{t('sandbox.ports.open')}
					</Button>
				</li>
			{:else}
				<li class="p-3 text-sm text-muted-foreground">{t('sandbox.ports.none')}</li>
			{/each}
		</ul>
	{/if}
</div>

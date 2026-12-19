<script lang="ts">
	import { AlertTriangle, Check, X } from '@lucide/svelte';
	import type { PackImportPreview } from '#lib/api/home-packs.ts';
	import { formatBytes } from '#lib/api/sandboxes.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { blockAccess } from '#lib/home/pack-sharing.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';

	// The dry run of a pack import (spec 26 §6.9): what it holds, what its script blocks can see and ask for, what it
	// needs and what it replaces. Nothing is installed until Install (or Downgrade) is chosen. Without `oninstall` (an
	// agent's install_home_pack approval, spec 26 §6.10) it only shows the pack: the approval card has the buttons.

	let {
		preview,
		busy = false,
		oninstall,
		oncancel
	}: {
		preview: PackImportPreview;
		busy?: boolean;
		oninstall?: (downgrade: boolean) => void;
		oncancel?: () => void;
	} = $props();

	const kinds: Record<string, MessageKey> = {
		theme: 'settings.home.share.kind.theme',
		design: 'settings.home.share.kind.design',
		block: 'settings.home.share.kind.block'
	};
	const valid = $derived(preview.validation.valid);
	const warnings = $derived(preview.validation.warnings);
</script>

<section
	class="flex flex-col gap-4 rounded-lg border p-4"
	aria-label={preview.title}
	data-testid="pack-import-preview"
>
	<header class="flex flex-col gap-1">
		<h3 class="text-base font-semibold">{preview.title}</h3>
		<p class="text-sm text-muted-foreground">
			<span class="font-mono">{preview.key}</span>
			{#if preview.authorName}· {t('settings.home.share.by', { author: preview.authorName })}{/if}
			· {t('settings.home.share.version', { version: preview.version })}
			{#if preview.license}· {preview.license}{/if}
		</p>
		{#if preview.description}
			<p class="text-sm">{preview.description}</p>
		{/if}
		<p class="text-xs text-muted-foreground" data-testid="pack-import-status">
			{#if preview.downgrade}
				{t('settings.home.share.downgradeNote', { version: preview.replaces ?? '' })}
			{:else if preview.replaces}
				{t('settings.home.share.replaces', { version: preview.replaces })}
			{:else}
				{t('settings.home.share.new')}
			{/if}
			· {t('settings.home.share.files', {
				count: preview.fileCount,
				size: formatBytes(preview.sizeBytes)
			})}
		</p>
	</header>

	{#if preview.items.length}
		<div class="flex flex-col gap-2">
			<h4 class="text-sm font-medium">{t('settings.home.share.items')}</h4>
			<ul class="grid gap-2 sm:grid-cols-2">
				{#each preview.items as item (`${item.kind}:${item.name}`)}
					<li class="flex items-center gap-3 rounded-md border p-2 text-sm">
						{#if item.previewDataUrl}
							<img src={item.previewDataUrl} alt="" class="h-10 w-16 rounded object-cover" />
						{/if}
						<span class="flex min-w-0 flex-col">
							<span class="truncate font-medium">{item.title}</span>
							<span class="text-xs text-muted-foreground">
								{kinds[item.kind] ? t(kinds[item.kind]) : item.kind}
							</span>
						</span>
					</li>
				{/each}
			</ul>
		</div>
	{/if}

	{#if preview.blocks.length}
		<div class="flex flex-col gap-1" data-testid="pack-import-blocks">
			<h4 class="text-sm font-medium">{t('settings.home.share.blocks')}</h4>
			{#each preview.blocks as block (block.name)}
				<p class="text-sm">{blockAccess(block).join(' ')}</p>
			{/each}
		</div>
	{/if}

	{#if preview.dependencies.length}
		<div class="flex flex-col gap-1">
			<h4 class="text-sm font-medium">{t('settings.home.share.dependencies')}</h4>
			<ul class="flex flex-col gap-1 text-sm">
				{#each preview.dependencies as dependency (dependency.key)}
					<li class="flex items-center gap-2">
						{#if dependency.installedVersion}
							<Check class="size-4 text-primary" />
							{t('settings.home.share.dependencyFound', {
								key: dependency.key,
								range: dependency.range,
								version: dependency.installedVersion
							})}
						{:else}
							<X class="size-4 text-destructive" />
							{t('settings.home.share.dependencyMissing', {
								key: dependency.key,
								range: dependency.range
							})}
						{/if}
					</li>
				{/each}
			</ul>
		</div>
	{/if}

	{#if !valid}
		<div class="flex flex-col gap-1 text-sm text-destructive" role="alert">
			<p class="font-medium">{t('settings.home.share.problems')}</p>
			<ul class="list-disc pl-5">
				{#each preview.validation.errors as issue, i (i)}
					<li><span class="font-mono text-xs">{issue.path}</span> {issue.message}</li>
				{/each}
			</ul>
		</div>
	{/if}
	{#if warnings.length}
		<details class="text-sm">
			<summary class="flex cursor-pointer items-center gap-1.5 text-muted-foreground">
				<AlertTriangle class="size-4" />{t('settings.home.share.warnings')} ({warnings.length})
			</summary>
			<ul class="mt-1 list-disc pl-5">
				{#each warnings as issue, i (i)}
					<li><span class="font-mono text-xs">{issue.path}</span> {issue.message}</li>
				{/each}
			</ul>
		</details>
	{/if}

	{#if oninstall}
		<div class="flex flex-wrap gap-2">
			{#if preview.downgrade}
				<Button
					variant="destructive"
					disabled={!valid || busy}
					onclick={() => oninstall(true)}
					data-testid="pack-import-install"
				>
					{t('settings.home.share.downgrade')}
				</Button>
			{:else}
				<Button
					disabled={!valid || busy}
					onclick={() => oninstall(false)}
					data-testid="pack-import-install"
				>
					{preview.replaces ? t('settings.home.share.update') : t('settings.home.share.install')}
				</Button>
			{/if}
			<Button variant="ghost" onclick={() => oncancel?.()} disabled={busy}>
				{t('common.cancel')}
			</Button>
		</div>
	{/if}
</section>

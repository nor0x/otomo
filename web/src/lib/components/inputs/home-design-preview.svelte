<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { getHomeCatalog, homeQueryKeys } from '#lib/api/home.ts';
	import { diffLines } from '#lib/api/agents.ts';
	import type { ApprovalPreview } from '#lib/api/inputs.ts';
	import PackImportPreview from '#lib/components/settings/pack-import-preview.svelte';
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { parseHomeDesignPreview, type DesignSide } from '#lib/home/approval-preview.ts';
	import type { TemplateAllowList } from '#lib/home/sanitize.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import ApprovalHomeSurface from './approval-home-surface.svelte';

	// The approval card of the home tools (spec 26 §6.10): for a write to the active design or set_home_design, the
	// design before and after as small live home surfaces and the files that change; for install_home_pack, what the
	// pack holds and what its script blocks can see and do, or why it cannot be installed.

	let { preview }: { preview: ApprovalPreview } = $props();

	const parsed = $derived(parseHomeDesignPreview(preview));

	const catalog = createQuery(() => ({
		queryKey: homeQueryKeys.catalog,
		queryFn: getHomeCatalog,
		staleTime: Infinity,
		enabled: parsed.kind === 'design'
	}));
	const allowList = $derived((catalog.data?.allowList ?? null) as TemplateAllowList | null);

	const rowColors = {
		same: '',
		removed: 'bg-destructive/10',
		added: 'bg-status-ok/10',
		changed: 'bg-status-waiting/10'
	};
</script>

{#snippet surface(title: string, value: DesignSide, which: 'before' | 'after')}
	<div class="flex min-w-0 flex-col gap-1" data-testid="preview-{which}">
		<p class="text-xs font-semibold">
			{title}
			{#if value.ref}<span class="font-mono font-normal text-muted-foreground">
					{value.ref}
				</span>{/if}
		</p>
		{#if value.design}
			<ApprovalHomeSurface design={value.design} {allowList} />
		{:else}
			<p class="rounded-md border p-3 text-xs text-muted-foreground">
				{t(which === 'after' ? 'approval.home.notValid' : 'approval.home.none')}
			</p>
		{/if}
	</div>
{/snippet}

<div class="flex flex-col gap-3 rounded-md border p-2" data-testid="approval-preview">
	{#if parsed.kind === 'error'}
		<p class="text-sm text-destructive" role="alert" data-testid="approval-home-error">
			{t('approval.home.installError', { reason: parsed.message })}
		</p>
	{:else if parsed.kind === 'install'}
		<PackImportPreview preview={parsed.pack} />
	{:else}
		<div class="grid gap-3 sm:grid-cols-2">
			{@render surface(t('approval.preview.before'), parsed.before, 'before')}
			{@render surface(t('approval.preview.after'), parsed.after, 'after')}
		</div>
		{#if parsed.files.length}
			<details class="text-xs" data-testid="approval-home-files">
				<summary class="cursor-pointer text-muted-foreground">
					{t('approval.home.files', { count: parsed.files.length })}
				</summary>
				<div class="mt-2 flex flex-col gap-2">
					{#each parsed.files as file (file.path)}
						<div class="flex flex-col gap-1">
							<p class="font-mono">
								{file.path}
								{#if file.before === null}
									<span class="text-status-ok">{t('approval.home.added')}</span>
								{:else if file.after === null}
									<span class="text-destructive">{t('approval.home.removed')}</span>
								{/if}
							</p>
							<div
								{@attach scrollable}
								class="max-h-64 overflow-auto rounded-md border font-mono text-xs"
							>
								<table class="w-full border-collapse">
									<tbody>
										{#each diffLines(file.before ?? '', file.after ?? '') as row, index (index)}
											{#if row.kind !== 'same'}
												<tr class={cn(rowColors[row.kind])} data-kind={row.kind}>
													<td class="w-1/2 border-r px-2 py-0.5 align-top whitespace-pre-wrap">
														{row.left ?? ''}
													</td>
													<td class="w-1/2 px-2 py-0.5 align-top whitespace-pre-wrap">
														{row.right ?? ''}
													</td>
												</tr>
											{/if}
										{/each}
									</tbody>
								</table>
							</div>
						</div>
					{/each}
				</div>
			</details>
		{/if}
	{/if}
</div>

<script lang="ts">
	import type { PackIssue, PackValidation } from '#lib/api/home-packs.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The code editor's validation panel (spec 26 §6.4): the server's errors, warnings and removed elements for the
	// draft, each a button that opens its file at its line.

	let {
		validation,
		checking = false,
		onopen
	}: {
		validation: PackValidation | null;
		checking?: boolean;
		onopen: (issue: PackIssue) => void;
	} = $props();

	const groups = $derived(
		validation
			? ([
					['error', validation.errors],
					['warning', validation.warnings],
					['removed', validation.removed]
				] as const)
			: []
	);
	const count = $derived(
		validation
			? validation.errors.length + validation.warnings.length + validation.removed.length
			: 0
	);

	/** `path#/pointer` → path. */
	const fileOf = (path: string) => path.split('#')[0];
</script>

<section
	class="flex max-h-48 min-h-0 flex-col border-t text-sm"
	aria-labelledby="home-validation-title"
	data-testid="home-validation"
	data-valid={validation?.valid ?? ''}
>
	<h3 id="home-validation-title" class="flex items-center gap-2 px-3 py-1.5 text-xs font-semibold">
		{t('homeEditor.validation.title')}
		<span class="font-normal text-muted-foreground" aria-live="polite">
			{#if checking}
				{t('homeEditor.validation.checking')}
			{:else if validation && count === 0}
				{t('homeEditor.validation.ok')}
			{:else if validation}
				{t('homeEditor.validation.counts', {
					errors: validation.errors.length,
					warnings: validation.warnings.length,
					removed: validation.removed.length
				})}
			{/if}
		</span>
	</h3>
	{#if count}
		<ul class="min-h-0 overflow-y-auto px-1 pb-1">
			{#each groups as [kind, issues] (kind)}
				{#each issues as issue, index (`${kind}-${index}`)}
					<li>
						<button
							type="button"
							class="flex w-full items-baseline gap-2 rounded px-2 py-1 text-left hover:bg-muted"
							onclick={() => onopen(issue)}
							data-kind={kind}
						>
							<span
								class={cn(
									'shrink-0 rounded px-1 text-[10px] font-semibold uppercase',
									kind === 'error'
										? 'bg-destructive text-destructive-foreground'
										: kind === 'warning'
											? 'bg-[var(--status-waiting)] text-black'
											: 'bg-muted text-muted-foreground'
								)}
							>
								{t(`homeEditor.validation.${kind}`)}
							</span>
							<span class="shrink-0 font-mono text-xs text-muted-foreground">
								{fileOf(issue.path)}{issue.line ? `:${issue.line}` : ''}
							</span>
							<span class="min-w-0">{issue.message}</span>
						</button>
					</li>
				{/each}
			{/each}
		</ul>
	{/if}
</section>

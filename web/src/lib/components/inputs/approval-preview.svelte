<script lang="ts" module>
	const mark = {
		before: 'rounded-sm bg-destructive/10 px-1 text-destructive',
		after: 'rounded-sm bg-status-running/10 px-1 text-status-running'
	};
</script>

<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import type { ApprovalPreview } from '#lib/api/inputs.ts';
	import { navItems } from '#lib/components/shell/nav.ts';
	import { isKnownWidget, normalizeLayout, type Layout } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The before/after view of an approval (D34). For the layout (spec 20 §6.2) it lists the sidebar and the dashboard
	// widgets side by side and marks what changes; other documents show both as JSON.

	let { preview }: { preview: ApprovalPreview } = $props();

	const labels = new Map(navItems.map((item) => [item.id as string, item.label]));

	interface Row {
		text: string;
		changed: boolean;
	}

	function widgetText(w: Layout['home']['widgets'][number]): string {
		const type = isKnownWidget(w) ? t(`layout.widget.${w.type}`) : w.type;
		const title = w.title ? ` “${w.title}”` : '';
		return `${type}${title} · ${t(`layout.size.${w.size}`)}`;
	}

	function rows(layout: Layout, other: Layout): { sidebar: Row[]; widgets: Row[]; flags: Row[] } {
		const otherWidgets = new Set(other.home.widgets.map((w) => JSON.stringify(w)));
		return {
			sidebar: layout.sidebar.items.map((id, i) => {
				const label = labels.get(id);
				return { text: label ? t(label) : id, changed: other.sidebar.items[i] !== id };
			}),
			widgets: layout.home.widgets.map((w, i) => ({
				text: widgetText(w),
				changed: !otherWidgets.has(JSON.stringify(w)) || other.home.widgets[i]?.id !== w.id
			})),
			flags: [
				{
					text: layout.sidebar.collapsed
						? t('approval.layout.collapsed')
						: t('approval.layout.expanded'),
					changed: layout.sidebar.collapsed !== other.sidebar.collapsed
				},
				{
					text: t('approval.layout.pinned', { count: layout.sidebar.pinnedAgentIds.length }),
					changed:
						layout.sidebar.pinnedAgentIds.join(',') !== other.sidebar.pinnedAgentIds.join(',')
				}
			]
		};
	}

	const layouts = $derived(
		preview.kind === 'layout'
			? { before: normalizeLayout(preview.before), after: normalizeLayout(preview.after) }
			: null
	);
</script>

{#snippet column(title: string, layout: Layout, other: Layout, side: 'before' | 'after')}
	{@const r = rows(layout, other)}
	<div class="flex min-w-0 flex-col gap-2" data-testid="preview-{side}">
		<p class="text-xs font-semibold">{title}</p>
		<div class="flex flex-col gap-1">
			<p class="text-xs text-muted-foreground">{t('approval.layout.sidebar')}</p>
			<ul class="flex flex-col text-xs">
				{#each r.sidebar as row, i (i)}
					<li class={cn('truncate', row.changed && mark[side])}>{row.text}</li>
				{/each}
				{#each r.flags as row, i (i)}
					<li class={cn('truncate text-muted-foreground', row.changed && mark[side])}>
						{row.text}
					</li>
				{/each}
			</ul>
		</div>
		<div class="flex flex-col gap-1">
			<p class="text-xs text-muted-foreground">{t('approval.layout.widgets')}</p>
			<ul class="flex flex-col text-xs" data-testid="preview-{side}-widgets">
				{#each r.widgets as row, i (i)}
					<li class={cn('truncate', row.changed && mark[side])}>{row.text}</li>
				{:else}
					<li class="text-muted-foreground">{t('approval.layout.noWidgets')}</li>
				{/each}
			</ul>
		</div>
	</div>
{/snippet}

{#if layouts}
	<div class="grid grid-cols-2 gap-3 rounded-md border p-2" data-testid="approval-preview">
		{@render column(t('approval.preview.before'), layouts.before, layouts.after, 'before')}
		{@render column(t('approval.preview.after'), layouts.after, layouts.before, 'after')}
	</div>
{:else}
	<div class="grid gap-2 sm:grid-cols-2" data-testid="approval-preview">
		<div class="flex min-w-0 flex-col gap-1">
			<p class="text-xs font-semibold">{t('approval.preview.before')}</p>
			<pre
				{@attach scrollable}
				class="max-h-64 overflow-auto rounded-md bg-muted p-2 text-xs">{JSON.stringify(
					preview.before,
					null,
					2
				)}</pre>
		</div>
		<div class="flex min-w-0 flex-col gap-1">
			<p class="text-xs font-semibold">{t('approval.preview.after')}</p>
			<pre
				{@attach scrollable}
				class="max-h-64 overflow-auto rounded-md bg-muted p-2 text-xs">{JSON.stringify(
					preview.after,
					null,
					2
				)}</pre>
		</div>
	</div>
{/if}

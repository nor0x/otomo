<script lang="ts" module>
	const mark = {
		before: 'rounded-sm bg-destructive/10 px-1 text-destructive',
		after: 'rounded-sm bg-status-running/10 px-1 text-status-running'
	};
</script>

<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import type { ApprovalPreview } from '#lib/api/inputs.ts';
	import { labelOf } from '#lib/components/shell/nav.ts';
	import { homeDesignPreviewKind } from '#lib/home/approval-preview.ts';
	import { isKnownWidget, normalizeLayout, type Layout } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import HomeDesignPreview from './home-design-preview.svelte';

	// The before/after view of an approval (D34). For the layout (spec 20 §6.2, version 2 of spec 23 §4.5) it lists the
	// rail's shortcuts and options, the room's options and the board's widgets side by side and marks what changes; the
	// home tools' designs (spec 26 §6.10) render as home surfaces; other documents show both as JSON.

	let { preview }: { preview: ApprovalPreview } = $props();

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
		const flag = (text: string, changed: boolean): Row => ({ text, changed });
		return {
			sidebar: layout.rail.shortcuts.map((id, i) => {
				const label = labelOf(id);
				return { text: label ? t(label) : id, changed: other.rail.shortcuts[i] !== id };
			}),
			widgets: layout.home.widgets.map((w, i) => ({
				text: widgetText(w),
				changed: !otherWidgets.has(JSON.stringify(w)) || other.home.widgets[i]?.id !== w.id
			})),
			flags: [
				flag(
					layout.rail.expanded ? t('approval.layout.expanded') : t('approval.layout.collapsed'),
					layout.rail.expanded !== other.rail.expanded
				),
				flag(
					t('approval.layout.railAgents', { count: layout.rail.agentIds.length }),
					layout.rail.agentIds.join(',') !== other.rail.agentIds.join(',')
				),
				flag(
					layout.room.showResting
						? t('approval.layout.restingShown')
						: t('approval.layout.restingHidden'),
					layout.room.showResting !== other.room.showResting
				),
				flag(
					layout.room.board ? t('approval.layout.boardShown') : t('approval.layout.boardHidden'),
					layout.room.board !== other.room.board
				)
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

{#if preview.kind === homeDesignPreviewKind}
	<HomeDesignPreview {preview} />
{:else if layouts}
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

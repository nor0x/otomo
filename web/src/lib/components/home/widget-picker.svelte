<script lang="ts">
	import {
		CalendarClock,
		ChartColumn,
		FileText,
		Inbox,
		ListChecks,
		MessageSquareText,
		NotebookPen,
		Pin,
		Play
	} from '@lucide/svelte';
	import type { Component } from 'svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { widgetTypes, type WidgetType } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// The widget picker of the layout editor (spec 20 §6.2): every widget type of the board with a line on what it shows
	// (the agent grid is retired: the room shows the agents, spec 23 §4.5).

	let { open = $bindable(false), onpick }: { open?: boolean; onpick: (type: WidgetType) => void } =
		$props();

	const icons: Record<WidgetType, Component> = {
		inbox: Inbox,
		runningNow: Play,
		upcomingJobs: CalendarClock,
		usage: ChartColumn,
		pinnedArtifacts: Pin,
		artifact: FileText,
		markdown: NotebookPen,
		quickPrompt: MessageSquareText,
		jobStatus: ListChecks
	};
</script>

<Dialog
	bind:open
	title={t('layout.addWidget')}
	description={t('layout.addWidget.body')}
	class="max-h-[80vh] overflow-y-auto p-5"
>
	<h2 class="text-base font-semibold">{t('layout.addWidget')}</h2>
	<p class="mb-4 text-sm text-muted-foreground">{t('layout.addWidget.body')}</p>
	<ul class="grid gap-2 sm:grid-cols-2" data-testid="widget-picker">
		{#each widgetTypes as type (type)}
			{@const Icon = icons[type]}
			<li>
				<button
					type="button"
					class="flex h-full w-full items-start gap-3 rounded-md border p-3 text-left transition-colors hover:bg-muted"
					data-testid="widget-pick-{type}"
					onclick={() => {
						open = false;
						onpick(type);
					}}
				>
					<Icon class="mt-0.5 size-4 shrink-0 text-muted-foreground" />
					<span class="flex min-w-0 flex-col gap-0.5">
						<span class="text-sm font-medium">{t(`layout.widget.${type}`)}</span>
						<span class="text-xs text-muted-foreground">{t(`layout.widget.${type}.body`)}</span>
					</span>
				</button>
			</li>
		{/each}
	</ul>
</Dialog>

<script lang="ts">
	import type { StackedDay } from '#lib/api/usage.ts';
	import { niceTicks, seriesColor } from './chart.ts';
	import { otherSeries } from '#lib/api/usage.ts';

	// Stacked columns, one per day (dataviz conventions): thin columns (≤ 24px) growing from one baseline with a 4px
	// rounded top, 2px surface gaps between segments, hairline gridlines, a hover/focus tooltip per column, a legend
	// for two or more series. Values and labels are plain text (never HTML).

	let {
		days,
		series,
		seriesName,
		format,
		dayLabel,
		label,
		compact = false,
		nameSingle = false,
		height = 180
	}: {
		days: StackedDay[];
		/** Series keys in color order (see `stackByDay`). */
		series: string[];
		seriesName: (key: string) => string;
		format: (value: number) => string;
		dayLabel: (day: string) => string;
		/** What the chart shows, for screen readers. */
		label: string;
		/** No axis labels or legend (dashboard widget). */
		compact?: boolean;
		/** Name the series in the tooltip even when there is only one (a split by agent with one agent). */
		nameSingle?: boolean;
		height?: number;
	} = $props();

	const max = $derived(Math.max(0, ...days.map((d) => d.total)));
	const ticks = $derived(niceTicks(max, compact ? 2 : 4));
	const top = $derived(ticks[ticks.length - 1] || 1);
	let hovered = $state<number | null>(null);

	function colorOf(key: string): string {
		return seriesColor(series.indexOf(key), key === otherSeries);
	}

	/** Every n-th day gets an axis label, so labels never collide. */
	const labelEvery = $derived(Math.max(1, Math.ceil(days.length / (compact ? 4 : 8))));
</script>

<div class="flex min-w-0 flex-col gap-2" data-testid="column-chart">
	<div class="relative flex min-w-0" style:height="{height}px">
		{#if !compact}
			<div
				class="relative w-14 shrink-0 text-right text-[10px] text-muted-foreground tabular-nums"
				aria-hidden="true"
			>
				{#each ticks as tick (tick)}
					<span
						class="absolute right-2 -translate-y-1/2"
						style:bottom="calc({(tick / top) * 100}% - 0.5em)"
					>
						{format(tick)}
					</span>
				{/each}
			</div>
		{/if}
		<div class="relative min-w-0 flex-1">
			{#each ticks as tick (tick)}
				<div
					class="pointer-events-none absolute inset-x-0 border-t border-[var(--chart-grid)]"
					style:bottom="{(tick / top) * 100}%"
				></div>
			{/each}
			<div class="absolute inset-0 flex items-stretch" role="list" aria-label={label}>
				{#each days as day, i (day.day)}
					<!-- svelte-ignore a11y_no_noninteractive_tabindex -->
					<div
						role="listitem"
						tabindex="0"
						class="group relative flex min-w-0 flex-1 cursor-default flex-col items-center justify-end outline-none"
						aria-label="{dayLabel(day.day)}: {format(day.total)}"
						onmouseenter={() => (hovered = i)}
						onmouseleave={() => (hovered = null)}
						onfocus={() => (hovered = i)}
						onblur={() => (hovered = null)}
						data-testid="chart-column"
						data-day={day.day}
					>
						<div
							class="flex w-full max-w-6 flex-col-reverse gap-[2px] overflow-hidden rounded-t px-[1px] group-focus-visible:ring-2 group-focus-visible:ring-ring"
							style:height="{(day.total / top) * 100}%"
						>
							{#each day.segments as segment (segment.series)}
								<div
									class="w-full shrink-0"
									style:flex-grow={segment.value}
									style:background={colorOf(segment.series)}
								></div>
							{/each}
						</div>
						{#if hovered === i}
							<div
								role="tooltip"
								class="pointer-events-none absolute bottom-full z-20 mb-1 w-max max-w-56 rounded-md border bg-surface px-2.5 py-1.5 text-xs shadow-md {i <
								days.length / 2
									? 'left-0'
									: 'right-0'}"
								data-testid="chart-tooltip"
							>
								<div class="font-medium">{dayLabel(day.day)}</div>
								<div class="tabular-nums">{format(day.total)}</div>
								{#if series.length > 1 || nameSingle}
									{#each day.segments as segment (segment.series)}
										<div class="flex items-center gap-1.5 text-muted-foreground">
											<span
												class="size-2 shrink-0 rounded-sm"
												style:background={colorOf(segment.series)}
											></span>
											<span class="min-w-0 flex-1 truncate">{seriesName(segment.series)}</span>
											<span class="tabular-nums">{format(segment.value)}</span>
										</div>
									{/each}
								{/if}
							</div>
						{/if}
					</div>
				{/each}
			</div>
		</div>
	</div>
	<div class="flex min-w-0 text-[10px] text-muted-foreground" aria-hidden="true">
		{#if !compact}<div class="w-14 shrink-0"></div>{/if}
		<div class="flex min-w-0 flex-1">
			{#each days as day, i (day.day)}
				<div class="min-w-0 flex-1 overflow-visible text-center whitespace-nowrap">
					{#if i % labelEvery === 0}{dayLabel(day.day)}{/if}
				</div>
			{/each}
		</div>
	</div>
	{#if !compact && series.length > 1}
		<ul class="flex flex-wrap gap-x-4 gap-y-1 text-xs" data-testid="chart-legend">
			{#each series as key (key)}
				<li class="flex min-w-0 items-center gap-1.5">
					<span class="size-2.5 shrink-0 rounded-sm" style:background={colorOf(key)}></span>
					<span class="truncate">{seriesName(key)}</span>
				</li>
			{/each}
		</ul>
	{/if}
</div>

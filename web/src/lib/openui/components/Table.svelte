<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { t } from '#lib/i18n/t.ts';
	import { asText, formatValue, type ValueFormat } from '../format.ts';
	import { OPENUI_LIMITS } from '../limits.ts';

	let { props }: ComponentRenderProps<PropsOf<'Table'>> = $props();

	type ColumnProps = PropsOf<'Column'>;
	const pageSize = 50;
	const columns = $derived(props.columns.map((c) => c.props));
	let sort = $state<{ index: number; descending: boolean } | null>(null);
	let page = $state(0);

	function cell(row: unknown, column: ColumnProps, index: number): unknown {
		if (Array.isArray(row)) {
			const at = /^\d+$/.test(column.key) ? Number(column.key) : index;
			return row[at];
		}
		return row !== null && typeof row === 'object'
			? (row as Record<string, unknown>)[column.key]
			: row;
	}

	function alignClass(align: ColumnProps['align'], format: ValueFormat | undefined): string {
		const side =
			align ??
			(format && format !== 'text' && format !== 'date' && format !== 'datetime'
				? 'right'
				: 'left');
		return side === 'right' ? 'text-right' : side === 'center' ? 'text-center' : 'text-left';
	}

	function compare(a: unknown, b: unknown): number {
		if (typeof a === 'number' && typeof b === 'number') return a - b;
		return asText(a).localeCompare(asText(b), undefined, { numeric: true });
	}

	function toggleSort(index: number) {
		sort =
			sort?.index === index
				? sort.descending
					? null
					: { index, descending: true }
				: { index, descending: false };
		page = 0;
	}

	const rows = $derived.by(() => {
		const all: unknown[] = props.rows.slice(0, OPENUI_LIMITS.tableRows);
		if (!sort) return all;
		const { index, descending } = sort;
		const column = columns[index];
		if (!column) return all;
		return [...all].sort(
			(a, b) => compare(cell(a, column, index), cell(b, column, index)) * (descending ? -1 : 1)
		);
	});
	const pages = $derived(Math.max(1, Math.ceil(rows.length / pageSize)));
	const visible = $derived(rows.slice(page * pageSize, page * pageSize + pageSize));
</script>

<div class="min-w-0" data-ou="Table">
	<div class="overflow-x-auto rounded-lg border">
		<table class="w-full text-sm">
			{#if props.caption}<caption class="px-3 py-2 text-left text-xs text-muted-foreground">
					{props.caption}
				</caption>{/if}
			<thead class="bg-muted/50">
				<tr>
					{#each columns as column, index (index)}
						<th
							scope="col"
							class={['px-3 py-2 font-medium', alignClass(column.align, column.format)]}
							aria-sort={sort?.index === index
								? sort.descending
									? 'descending'
									: 'ascending'
								: undefined}
						>
							<button
								type="button"
								class="inline-flex items-center gap-1 hover:underline"
								onclick={() => toggleSort(index)}
							>
								{column.label}{#if sort?.index === index}<span aria-hidden="true">
										{sort.descending ? '▼' : '▲'}
									</span>{/if}
							</button>
						</th>
					{/each}
				</tr>
			</thead>
			<tbody class="divide-y">
				{#each visible as row, r (r)}
					<tr>
						{#each columns as column, index (index)}
							<td class={['px-3 py-1.5', alignClass(column.align, column.format)]}>
								{formatValue(cell(row, column, index), column.format)}
							</td>
						{/each}
					</tr>
				{/each}
			</tbody>
		</table>
	</div>
	{#if pages > 1}
		<div class="mt-1 flex items-center justify-end gap-2 text-xs text-muted-foreground">
			<button
				type="button"
				class="hover:text-foreground disabled:opacity-40"
				disabled={page === 0}
				onclick={() => (page -= 1)}
			>
				{t('openui.table.previous')}
			</button>
			<span>{t('openui.table.page', { page: page + 1, pages })}</span>
			<button
				type="button"
				class="hover:text-foreground disabled:opacity-40"
				disabled={page >= pages - 1}
				onclick={() => (page += 1)}
			>
				{t('openui.table.next')}
			</button>
		</div>
	{/if}
</div>

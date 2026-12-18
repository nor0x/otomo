<script lang="ts" module>
	import type { WidgetSize } from '#lib/state/layout.svelte.ts';

	/** Columns of the 4-column dashboard grid (spec 20 §4.1); phones show every widget full width. */
	export const sizeClasses: Record<WidgetSize, string> = {
		sm: 'sm:col-span-1',
		md: 'sm:col-span-2',
		lg: 'sm:col-span-3',
		full: 'sm:col-span-4'
	};
</script>

<script lang="ts">
	import type { Snippet } from 'svelte';
	import { ArrowDown, ArrowUp, GripVertical, Maximize2, Settings2, Trash2 } from '@lucide/svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import { widgetSizes, type Widget } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// One dashboard widget in its grid cell. In edit mode it gets a toolbar: a drag handle, move up/down (the keyboard
	// way to reorder), a size menu, configure and remove; its content is inert so clicks don't navigate away.

	let {
		widget,
		editing,
		first,
		last,
		configurable,
		dragging = false,
		onmove,
		onsize,
		onconfigure,
		onremove,
		ondragstart,
		ondragend,
		ondrop,
		children
	}: {
		widget: Widget;
		editing: boolean;
		first: boolean;
		last: boolean;
		configurable: boolean;
		dragging?: boolean;
		onmove: (delta: number) => void;
		onsize: (size: WidgetSize) => void;
		onconfigure: () => void;
		onremove: () => void;
		ondragstart: () => void;
		ondragend: () => void;
		ondrop: () => void;
		children: Snippet;
	} = $props();

	let over = $state(false);
	const typeLabel = $derived(t(`layout.widget.${widget.type}` as never));
</script>

<div
	class={cn(
		'@container col-span-1 flex min-w-0 flex-col',
		sizeClasses[widget.size],
		editing && 'rounded-lg border border-dashed p-2',
		editing && over && 'border-primary bg-accent/30',
		dragging && 'opacity-50'
	)}
	data-testid="widget"
	data-id={widget.id}
	data-type={widget.type}
	data-size={widget.size}
	role="group"
	aria-label={widget.title || typeLabel}
	ondragover={(event) => {
		if (!editing) return;
		event.preventDefault();
		over = true;
	}}
	ondragleave={() => (over = false)}
	ondrop={(event) => {
		if (!editing) return;
		event.preventDefault();
		over = false;
		ondrop();
	}}
>
	{#if editing}
		<div class="mb-2 flex items-center gap-1" data-testid="widget-toolbar">
			<span
				class="cursor-grab rounded p-1 text-muted-foreground hover:bg-muted active:cursor-grabbing"
				draggable="true"
				role="button"
				tabindex="-1"
				aria-label={t('layout.drag')}
				title={t('layout.drag')}
				data-testid="widget-drag"
				ondragstart={(event) => {
					event.dataTransfer?.setData('text/plain', widget.id);
					if (event.dataTransfer) event.dataTransfer.effectAllowed = 'move';
					ondragstart();
				}}
				{ondragend}
			>
				<GripVertical class="size-4" />
			</span>
			<span class="min-w-0 flex-1 truncate text-xs font-medium text-muted-foreground">
				{typeLabel}
			</span>
			<Button
				variant="ghost"
				size="icon"
				disabled={first}
				aria-label={t('layout.moveUp')}
				title={t('layout.moveUp')}
				data-testid="widget-move-up"
				onclick={() => onmove(-1)}
			>
				<ArrowUp />
			</Button>
			<Button
				variant="ghost"
				size="icon"
				disabled={last}
				aria-label={t('layout.moveDown')}
				title={t('layout.moveDown')}
				data-testid="widget-move-down"
				onclick={() => onmove(1)}
			>
				<ArrowDown />
			</Button>
			<Menu
				items={widgetSizes.map((size) => ({
					label: t(`layout.size.${size}`),
					disabled: size === widget.size,
					onselect: () => onsize(size)
				}))}
			>
				{#snippet trigger({ props })}
					<Button
						{...props}
						variant="ghost"
						size="icon"
						aria-label={t('layout.size')}
						title={t('layout.size')}
						data-testid="widget-size"
					>
						<Maximize2 />
					</Button>
				{/snippet}
			</Menu>
			{#if configurable}
				<Button
					variant="ghost"
					size="icon"
					aria-label={t('layout.configure')}
					title={t('layout.configure')}
					data-testid="widget-configure"
					onclick={onconfigure}
				>
					<Settings2 />
				</Button>
			{/if}
			<Button
				variant="ghost"
				size="icon"
				aria-label={t('layout.remove')}
				title={t('layout.remove')}
				data-testid="widget-remove"
				onclick={onremove}
			>
				<Trash2 />
			</Button>
		</div>
	{/if}
	<div class="flex min-w-0 flex-1 flex-col" inert={editing}>
		{@render children()}
	</div>
</div>

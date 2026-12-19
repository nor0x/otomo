<script lang="ts">
	import { Plus, Redo2, Settings2, Trash2, Undo2 } from '@lucide/svelte';
	import type { ResolvedTheme } from '#lib/api/home.ts';
	import HomeGrid from '#lib/components/home-surface/home-grid.svelte';
	import HomeSurface from '#lib/components/home-surface/home-surface.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import type { GridBlock, GridLayout } from '#lib/home/design.ts';
	import {
		addBlock,
		cellsOf,
		History,
		moveBlock,
		removeBlock,
		resizeBlock,
		rowsOf,
		updateBlock,
		type PickableBlock
	} from '#lib/home/grid-edit.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockPicker from './block-picker.svelte';
	import BlockSettings from './block-settings.svelte';

	// The grid editor (spec 26 §6.4, like spec 20's Arrange): the design rendered with live blocks, each covered by a
	// handle to drag it to another cell, a corner to resize it, and buttons for its settings and removal. Arrow keys
	// move the focused block, Shift+arrows resize it. Every step goes into the undo history and to `onchange`, which
	// writes the design file of the draft.

	let {
		layout: initial,
		theme,
		css = '',
		phone = false,
		blocks,
		schemas,
		onchange
	}: {
		layout: GridLayout;
		theme: ResolvedTheme | null | undefined;
		css?: string;
		/** Shows the phone stack (read-only). */
		phone?: boolean;
		blocks: PickableBlock[];
		/** Option schemas by block type. */
		schemas: Record<string, unknown>;
		onchange: (layout: GridLayout) => void;
	} = $props();

	// The editor starts from `layout`; the page re-creates it when the design file changes elsewhere.
	// svelte-ignore state_referenced_locally
	const history = new History<GridLayout>(initial);
	let current = $state(history.current);
	let canUndo = $state(false);
	let canRedo = $state(false);
	// The layout while a drag is under way; it becomes a step when the drag ends.
	let live = $state<GridLayout | null>(null);
	const shown = $derived(live ?? current);

	let picking = $state(false);
	let editing = $state<GridBlock | null>(null);

	function sync(next: GridLayout) {
		current = next;
		canUndo = history.canUndo;
		canRedo = history.canRedo;
		onchange(next);
	}

	const step = (next: GridLayout) => sync(history.push(next));
	const undo = () => history.canUndo && sync(history.undo());
	const redo = () => history.canRedo && sync(history.redo());

	let drag: {
		id: string;
		mode: 'move' | 'resize';
		start: { x: number; y: number };
		block: GridBlock;
		width: number;
	} | null = null;

	function startDrag(event: PointerEvent, block: GridBlock, mode: 'move' | 'resize') {
		if (event.button !== 0 || phone) return;
		event.preventDefault();
		event.stopPropagation();
		const grid = (event.currentTarget as HTMLElement).closest<HTMLElement>(
			'[data-testid="home-grid"]'
		);
		if (!grid) return;
		drag = {
			id: block.id,
			mode,
			start: { x: event.clientX, y: event.clientY },
			block,
			width: grid.clientWidth
		};
		window.addEventListener('pointermove', moveDrag);
		window.addEventListener('pointerup', endDrag);
		window.addEventListener('pointercancel', cancelDrag);
	}

	function moveDrag(event: PointerEvent) {
		if (!drag) return;
		const cells = cellsOf(current, drag.width, {
			x: event.clientX - drag.start.x,
			y: event.clientY - drag.start.y
		});
		const { block } = drag;
		live =
			drag.mode === 'move'
				? moveBlock(current, block.id, block.x + cells.x, block.y + cells.y)
				: resizeBlock(current, block.id, block.w + cells.x, rowsOf(block) + cells.y);
	}

	function stopListening() {
		window.removeEventListener('pointermove', moveDrag);
		window.removeEventListener('pointerup', endDrag);
		window.removeEventListener('pointercancel', cancelDrag);
		drag = null;
	}

	function endDrag() {
		const next = live;
		live = null;
		stopListening();
		if (next && JSON.stringify(next) !== JSON.stringify(current)) step(next);
	}

	function cancelDrag() {
		live = null;
		stopListening();
	}

	$effect(() => () => stopListening());

	function keydown(event: KeyboardEvent, block: GridBlock) {
		const moves: Record<string, [number, number]> = {
			ArrowLeft: [-1, 0],
			ArrowRight: [1, 0],
			ArrowUp: [0, -1],
			ArrowDown: [0, 1]
		};
		const delta = moves[event.key];
		if (delta) {
			event.preventDefault();
			step(
				event.shiftKey
					? resizeBlock(current, block.id, block.w + delta[0], rowsOf(block) + delta[1])
					: moveBlock(current, block.id, block.x + delta[0], block.y + delta[1])
			);
		} else if (event.key === 'Enter') {
			event.preventDefault();
			editing = block;
		} else if (event.key === 'Delete') {
			event.preventDefault();
			step(removeBlock(current, block.id));
		}
	}

	function pick(block: PickableBlock) {
		const wide = block.type === 'room' || block.type === 'board';
		const added = addBlock(current, block.type, {}, wide ? { w: 12, h: 4 } : { w: 6, h: 3 });
		step(added.layout);
	}

	function setGrid(change: Partial<Pick<GridLayout, 'rowHeight' | 'gap' | 'phone'>>) {
		step({ ...current, ...change });
	}

	const nameOf = (block: GridBlock) =>
		block.title || blocks.find((b) => b.type === block.type)?.title || block.type;
</script>

<div class="flex min-h-0 flex-1 flex-col" data-testid="home-grid-editor">
	<div class="flex flex-wrap items-end gap-2 border-b px-4 py-2">
		<Button
			size="sm"
			onclick={() => (picking = true)}
			disabled={phone}
			data-testid="home-add-block"
		>
			<Plus />{t('homeEditor.grid.add')}
		</Button>
		<Button
			size="icon"
			variant="ghost"
			onclick={undo}
			disabled={!canUndo}
			aria-label={t('homeEditor.undo')}
			title={t('homeEditor.undo')}
			data-testid="home-undo"
		>
			<Undo2 />
		</Button>
		<Button
			size="icon"
			variant="ghost"
			onclick={redo}
			disabled={!canRedo}
			aria-label={t('homeEditor.redo')}
			title={t('homeEditor.redo')}
			data-testid="home-redo"
		>
			<Redo2 />
		</Button>
		<div class="ml-auto flex flex-wrap items-end gap-3 text-sm">
			<div class="flex flex-col gap-1">
				<Label for="grid-row-height" class="text-xs">{t('homeEditor.grid.rowHeight')}</Label>
				<Input
					id="grid-row-height"
					type="number"
					class="h-8 w-20"
					min={24}
					max={240}
					value={current.rowHeight}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
						setGrid({
							rowHeight: Math.min(240, Math.max(24, Number(e.currentTarget.value) || 72))
						})}
				/>
			</div>
			<div class="flex flex-col gap-1">
				<Label for="grid-gap" class="text-xs">{t('homeEditor.grid.gap')}</Label>
				<Input
					id="grid-gap"
					type="number"
					class="h-8 w-20"
					min={0}
					max={48}
					value={current.gap}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
						setGrid({ gap: Math.min(48, Math.max(0, Number(e.currentTarget.value) || 0)) })}
				/>
			</div>
			<div class="flex flex-col gap-1">
				<Label for="grid-phone" class="text-xs">{t('homeEditor.grid.phone')}</Label>
				<select
					id="grid-phone"
					class="h-8 rounded-md border border-input bg-surface px-2 text-sm"
					value={current.phone}
					onchange={(e) => setGrid({ phone: e.currentTarget.value as GridLayout['phone'] })}
				>
					<option value="stack">{t('homeEditor.grid.phoneStack')}</option>
					<option value="fallback">{t('homeEditor.grid.phoneFallback')}</option>
				</select>
			</div>
		</div>
	</div>

	<div class="min-h-0 flex-1 overflow-auto bg-muted/40 p-4">
		<div
			class={phone ? 'mx-auto w-[390px] overflow-hidden rounded-xl border shadow' : 'w-full'}
			data-testid="home-editor-canvas"
		>
			<HomeSurface {theme} {css}>
				<div class="p-4 sm:p-6">
					{#if phone && current.phone === 'fallback'}
						<p class="text-sm text-muted-foreground">{t('homeEditor.grid.phoneFallbackNote')}</p>
					{:else}
						<HomeGrid layout={shown} {phone} edit={phone ? undefined : edit} />
					{/if}
				</div>
			</HomeSurface>
		</div>
	</div>
</div>

{#snippet edit(block: GridBlock)}
	<div
		class="pointer-events-none absolute inset-0 z-10"
		data-testid="home-edit-block"
		data-id={block.id}
	>
		<div
			role="button"
			tabindex="0"
			aria-roledescription={t('homeEditor.grid.movable')}
			aria-label={t('homeEditor.grid.blockLabel', { name: nameOf(block) })}
			aria-keyshortcuts="ArrowLeft ArrowRight ArrowUp ArrowDown Shift+ArrowDown Enter Delete"
			class="pointer-events-auto absolute inset-0 cursor-move touch-none rounded-md bg-primary/5 outline-2 outline-primary/60 outline-dashed focus-visible:bg-primary/10 focus-visible:outline-solid"
			onpointerdown={(e) => startDrag(e, block, 'move')}
			onkeydown={(e) => keydown(e, block)}
			data-testid="home-edit-move"
		></div>
		<span
			class="absolute top-1 left-1 rounded bg-surface/90 px-1.5 py-0.5 text-xs font-medium text-foreground shadow-sm"
		>
			{nameOf(block)} · {block.w}×{block.h === 'auto' ? t('homeEditor.grid.auto') : block.h}
		</span>
		<span class="pointer-events-auto absolute top-1 right-1 flex gap-1">
			<Button
				size="icon"
				variant="outline"
				class="size-7"
				aria-label={t('homeEditor.grid.settings', { name: nameOf(block) })}
				onclick={() => (editing = block)}
				data-testid="home-edit-settings"
			>
				<Settings2 />
			</Button>
			<Button
				size="icon"
				variant="outline"
				class="size-7"
				aria-label={t('homeEditor.grid.remove', { name: nameOf(block) })}
				onclick={() => step(removeBlock(current, block.id))}
				data-testid="home-edit-remove"
			>
				<Trash2 />
			</Button>
		</span>
		<span
			aria-hidden="true"
			class="pointer-events-auto absolute right-0 bottom-0 size-5 cursor-se-resize touch-none rounded-tl-md border-t-2 border-l-2 border-primary bg-surface"
			onpointerdown={(e) => startDrag(e, block, 'resize')}
			data-testid="home-edit-resize"
		></span>
	</div>
{/snippet}

<BlockPicker bind:open={picking} {blocks} onpick={pick} />
<BlockSettings
	bind:block={editing}
	schema={editing ? (schemas[editing.type] ?? null) : null}
	onapply={(id: string, patch: Partial<GridBlock>) => step(updateBlock(current, id, patch))}
/>

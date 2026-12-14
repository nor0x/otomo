<script lang="ts">
	import { X } from '@lucide/svelte';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import RightPanelContent from './right-panel-content.svelte';

	const min = 280;
	const max = 900;
	let dragging = $state(false);
	// While dragging, the width follows the pointer; it is saved (appearance preference) when the drag ends.
	let dragWidth = $state<number | null>(null);
	const width = $derived(dragWidth ?? preferences.rightPanelWidth);

	function startResize(event: PointerEvent) {
		dragging = true;
		const handle = event.currentTarget as HTMLElement;
		handle.setPointerCapture(event.pointerId);
		const startX = event.clientX;
		const startWidth = preferences.rightPanelWidth;
		const move = (e: PointerEvent) => {
			dragWidth = Math.round(Math.min(max, Math.max(min, startWidth + startX - e.clientX)));
		};
		const up = () => {
			dragging = false;
			handle.removeEventListener('pointermove', move);
			handle.removeEventListener('pointerup', up);
			if (dragWidth !== null && dragWidth !== preferences.rightPanelWidth)
				void preferences.update({ rightPanelWidth: dragWidth }).catch(() => {});
			dragWidth = null;
		};
		handle.addEventListener('pointermove', move);
		handle.addEventListener('pointerup', up);
	}

	function keyResize(event: KeyboardEvent) {
		const step = event.key === 'ArrowLeft' ? 16 : event.key === 'ArrowRight' ? -16 : 0;
		if (!step) return;
		event.preventDefault();
		void preferences
			.update({ rightPanelWidth: Math.min(max, Math.max(min, preferences.rightPanelWidth + step)) })
			.catch(() => {});
	}
</script>

<aside
	class="relative hidden h-full shrink-0 border-l bg-surface lg:flex lg:flex-col"
	style:width="{width}px"
	aria-label={t('shell.rightPanel')}
	data-testid="right-panel"
>
	<!-- A focusable separator is the ARIA window-splitter pattern. -->
	<!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
	<div
		role="separator"
		aria-orientation="vertical"
		aria-label={t('shell.resizePanel')}
		aria-valuenow={width}
		aria-valuemin={min}
		aria-valuemax={max}
		tabindex="0"
		class="absolute inset-y-0 -left-1 w-2 cursor-col-resize hover:bg-ring/30 {dragging
			? 'bg-ring/40'
			: ''}"
		onpointerdown={startResize}
		onkeydown={keyResize}
	></div>
	<div class="flex items-center justify-between border-b px-4 py-2">
		<span class="text-sm font-medium">{t('shell.rightPanel')}</span>
		<button
			type="button"
			class="rounded-md p-1 text-muted-foreground hover:bg-muted"
			aria-label={t('common.close')}
			onclick={() => (shell.rightPanelOpen = false)}
		>
			<X class="size-4" />
		</button>
	</div>
	<div class="min-h-0 flex-1 overflow-hidden p-3">
		<RightPanelContent />
	</div>
</aside>

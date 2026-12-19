<script lang="ts">
	import { onDestroy, onMount } from 'svelte';
	import type { EditorView } from '@codemirror/view';
	import { t } from '#lib/i18n/t.ts';

	// A CodeMirror 6 editor for one pack file (spec 26 §6.4), loaded on demand: Liquid templates, CSS, JSON and
	// script block code. `value` from outside (another editor changed the file) replaces the text without moving
	// the view; `jump` moves to a line, e.g. from the validation panel.

	let {
		path,
		value,
		onchange,
		label,
		jump = null
	}: {
		path: string;
		value: string;
		onchange: (text: string) => void;
		label: string;
		/** A line (1-based) and column to move the cursor to, e.g. from the validation panel; each new value jumps. */
		jump?: { line: number; column: number } | null;
	} = $props();

	let host = $state<HTMLDivElement>();
	let view: EditorView | null = null;
	let loaded = $state(false);
	let lib: typeof import('#lib/home/codemirror.ts') | null = null;
	// The text the editor last reported, so an echo of it is not set back.
	let reported = '';

	onMount(() => {
		void import('#lib/home/codemirror.ts').then((module) => {
			if (!host) return;
			lib = module;
			view = module.createEditor(host, {
				doc: value,
				path,
				label,
				onchange: (text) => {
					reported = text;
					onchange(text);
				}
			});
			reported = value;
			loaded = true;
		});
	});

	onDestroy(() => view?.destroy());

	// Another file, or the file changed outside the editor.
	let shownPath = $state('');
	$effect(() => {
		if (!loaded || !view || !lib) return;
		if (path !== shownPath) {
			shownPath = path;
			reported = value;
			lib.replaceDocument(view, value, path, label);
		} else if (value !== reported) {
			reported = value;
			lib.setText(view, value);
		}
	});

	$effect(() => {
		if (loaded && view && lib && jump) lib.gotoLine(view, jump.line, jump.column);
	});
</script>

<div
	class="relative min-h-0 flex-1 overflow-hidden rounded-md border"
	data-testid="home-code-editor"
>
	<div bind:this={host} class="h-full" data-path={path}></div>
	{#if !loaded}
		<p class="absolute inset-0 p-3 text-sm text-muted-foreground" aria-busy="true">
			{t('homeEditor.code.loading')}
		</p>
	{/if}
</div>

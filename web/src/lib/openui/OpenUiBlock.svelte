<script lang="ts">
	import {
		Renderer,
		type ActionEvent,
		type Library,
		type OpenUIError,
		type ParseResult
	} from '@openuidev/svelte-lang';
	import { CircleAlert, Copy, MoreHorizontal, FileCode, FilePlus } from '@lucide/svelte';
	import { onDestroy, untrack } from 'svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Menu, { type MenuItem } from '#lib/components/ui/menu.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { toOpenUiAction, type OpenUiAction } from './actions.ts';
	import { setOpenUiHost, type OpenUiHost, type OpenUiSurface } from './host.ts';
	import { otomoLibrary } from './library/index.ts';
	import { OPENUI_LIMITS } from './limits.ts';
	import {
		parsedLimitProblem,
		programBytes,
		renderedNodes,
		type LimitProblem
	} from './limits-check.ts';
	import { loadState, saveState } from './state.ts';
	import { createOpenUiTools, type OpenUiTools } from './tools.svelte.ts';

	// One OpenUI program on the page (spec 27 §6.1): svelte-lang's Renderer with otomo's library, the limits of §4.4,
	// an error card, the source menu, state kept per tab (§6.2) and otomo's read-only query tools (§5.6). What an
	// action does is the surface's business: `onaction` gets it checked (§6.3), or it is refused.

	let {
		source,
		streaming = false,
		aborted = false,
		surface = 'message',
		artifact,
		stateKey = null,
		initialState,
		tools,
		onaction,
		onsave,
		sendBlocked = null,
		library = otomoLibrary,
		oninspect
	}: {
		/** The program, without its fence. */
		source: string;
		/** The fence is still open and the entry still streams: no queries, controls disabled. */
		streaming?: boolean;
		/** The entry was stopped: renders what parses, without queries. */
		aborted?: boolean;
		surface?: OpenUiSurface;
		artifact?: { artifactId: string; version: number };
		/** Where the state is kept in sessionStorage; none keeps it for the page's life. */
		stateKey?: string | null;
		/** State when there is none kept (a submitted form's values, §6.2). */
		initialState?: Record<string, unknown>;
		/** Replaces otomo's query tools (tests, the editor's sample data); null runs no queries. */
		tools?: OpenUiTools | null;
		onaction?: (action: OpenUiAction) => void;
		/** Shows "Save as artifact" in the menu. */
		onsave?: () => void;
		/** Why `@ToAssistant` cannot send here; its controls are disabled with this tooltip (spec 27 §6.3). */
		sendBlocked?: string | null;
		/** Another library than otomo's: the conformance fixtures' test library. */
		library?: Library;
		/** The parse result and the errors after every change (tests). */
		oninspect?: (snapshot: { result: ParseResult | null; errors: OpenUIError[] }) => void;
	} = $props();

	const host: OpenUiHost = $state({
		get surface() {
			return surface;
		},
		get artifact() {
			return artifact;
		},
		get sendBlocked() {
			return sendBlocked;
		},
		pressed: null
	});
	setOpenUiHost(host);

	const provided = untrack(() => (tools === undefined ? createOpenUiTools(host) : null));
	onDestroy(() => provided?.release());
	const toolProvider = $derived(
		streaming || aborted ? null : tools === undefined ? (provided?.tools ?? null) : tools
	);

	const restored = untrack(() => loadState(stateKey) ?? initialState);

	let errors = $state.raw<OpenUIError[]>([]);
	let root = $state(false);
	let problem = $state<LimitProblem | null>(null);
	let showSource = $state(false);
	let showErrors = $state(false);
	let copied = $state(false);
	let container = $state<HTMLElement>();

	const tooLarge = $derived(programBytes(source) > OPENUI_LIMITS.programBytes ? 'size' : problem);
	const failures = $derived(errors.filter((e) => e.severity !== 'warning'));
	const broken = $derived(!streaming && !root && (failures.length > 0 || source.trim() !== ''));

	let result: ParseResult | null = null;

	function parsed(next: ParseResult | null) {
		result = next;
		root = !!next?.root;
		problem = parsedLimitProblem(next);
		oninspect?.({ result, errors });
	}

	function failed(list: OpenUIError[]) {
		errors = list;
		oninspect?.({ result, errors });
	}

	// After each render: the rendered components, with `@Each` expanded, stay within the limit.
	$effect(() => {
		if (!container || tooLarge) return;
		const observer = new MutationObserver(() => {
			if (renderedNodes(container!) > OPENUI_LIMITS.renderedNodes) problem = 'nodes';
		});
		observer.observe(container, { childList: true, subtree: true });
		return () => observer.disconnect();
	});

	function act(event: ActionEvent) {
		const label = host.pressed;
		host.pressed = null;
		const result = toOpenUiAction(event, label, surface);
		if ('refused' in result || !onaction) {
			console.warn(
				`[openui] action refused: ${'refused' in result ? result.refused : 'not available here'}`
			);
			return;
		}
		onaction(result.action);
	}

	function copySource() {
		void navigator.clipboard?.writeText(source).then(() => {
			copied = true;
			setTimeout(() => (copied = false), 1500);
		});
	}

	const menu = $derived<MenuItem[]>([
		{
			label: showSource ? t('openui.hideSource') : t('openui.showSource'),
			icon: FileCode,
			onselect: () => (showSource = !showSource)
		},
		{
			label: copied ? t('openui.copied') : t('openui.copySource'),
			icon: Copy,
			onselect: copySource
		},
		...(onsave ? [{ label: t('openui.saveAsArtifact'), icon: FilePlus, onselect: onsave }] : [])
	]);
</script>

<div
	class="group/ou relative min-w-0 rounded-xl border bg-background/40 p-3"
	data-testid="openui-block"
	data-surface={surface}
>
	{#if tooLarge}
		<p
			class="flex items-center gap-2 text-sm text-muted-foreground"
			role="status"
			data-testid="openui-too-large"
		>
			<CircleAlert class="size-4" />{t('openui.tooLarge')}
		</p>
	{:else}
		{#if broken}
			<p
				class="flex items-center gap-2 text-sm text-muted-foreground"
				role="status"
				data-testid="openui-error"
			>
				<CircleAlert class="size-4" />{t('openui.failed')}
			</p>
		{/if}
		<div bind:this={container} class="min-w-0" aria-busy={streaming}>
			<Renderer
				response={source}
				{library}
				isStreaming={streaming}
				initialState={restored}
				{toolProvider}
				onParseResult={parsed}
				onError={failed}
				onStateUpdate={(state) => saveState(stateKey, state)}
				onAction={act}
			/>
		</div>
	{/if}
	{#if aborted}
		<p class="mt-2 text-xs text-muted-foreground">{t('openui.stopped')}</p>
	{/if}
	{#if !streaming}
		<div class="mt-2 flex items-center justify-end gap-1">
			{#if failures.length && !broken && !tooLarge}
				<button
					type="button"
					class="inline-flex items-center gap-1 rounded px-1 text-xs text-muted-foreground hover:text-foreground"
					aria-expanded={showErrors}
					data-testid="openui-error-indicator"
					onclick={() => (showErrors = !showErrors)}
				>
					<CircleAlert class="size-3.5" />{t('openui.errors', { count: failures.length })}
				</button>
			{/if}
			<Menu items={menu}>
				{#snippet trigger({ props })}
					<Button
						{...props}
						variant="ghost"
						size="icon"
						class="size-7"
						aria-label={t('openui.menu')}
					>
						<MoreHorizontal class="size-4" />
					</Button>
				{/snippet}
			</Menu>
		</div>
	{/if}
	{#if showErrors || (broken && failures.length)}
		<ul
			class="mt-1 list-inside list-disc text-xs text-muted-foreground"
			data-testid="openui-error-list"
		>
			{#each failures.slice(0, 20) as error, index (index)}
				<li>{error.message}</li>
			{/each}
		</ul>
	{/if}
	{#if showSource}
		<pre
			class="mt-2 max-h-80 overflow-auto rounded-md bg-muted p-2 text-xs"
			data-testid="openui-source"><code>{source}</code></pre>
	{/if}
</div>

<script lang="ts">
	import { onDestroy, onMount, tick } from 'svelte';
	import { Search, X } from '@lucide/svelte';
	import type { Core, ElementDefinition, NodeSingular } from 'cytoscape';
	import {
		getEntity,
		getGraph,
		type KnowledgeBase,
		type KnowledgeEntity,
		type KnowledgeGraph
	} from '#lib/api/knowledge.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Graph explorer (spec 11 §7): a force-directed graph of entities and relations. Search starts from matching
	// entities; clicking a node opens its details (description, relations, source chunks) and expands its neighbors.

	let { kb }: { kb: KnowledgeBase } = $props();

	const palette = [
		'#0ea5e9',
		'#f59e0b',
		'#10b981',
		'#8b5cf6',
		'#ef4444',
		'#14b8a6',
		'#ec4899',
		'#64748b'
	];

	let container = $state<HTMLDivElement | null>(null);
	let cy: Core | null = null;
	let entity = $state('');
	let depth = $state(1);
	let busy = $state(false);
	let error = $state('');
	let truncated = $state(false);
	let empty = $state(false);
	let selected = $state<KnowledgeEntity | null>(null);
	let selectedError = $state('');

	// eslint-disable-next-line svelte/prefer-svelte-reactivity -- not rendered
	const typeColors = new Map<string, string>();

	function colorOf(type: string): string {
		if (!typeColors.has(type)) typeColors.set(type, palette[typeColors.size % palette.length]);
		return typeColors.get(type)!;
	}

	function elements(graph: KnowledgeGraph): ElementDefinition[] {
		return [
			...graph.nodes.map((n) => ({
				group: 'nodes' as const,
				data: {
					id: n.id,
					label: n.name,
					type: n.type,
					color: colorOf(n.type),
					size: 18 + Math.min(30, Math.sqrt(n.mentionCount) * 6)
				}
			})),
			...graph.edges.map((e) => ({
				group: 'edges' as const,
				data: { id: e.id, source: e.source, target: e.target, label: e.type }
			}))
		];
	}

	function layout() {
		cy?.layout({
			name: 'cose',
			animate: false,
			nodeDimensionsIncludeLabels: true,
			padding: 30
		}).run();
	}

	async function load(replace: boolean, name = entity, d = depth) {
		busy = true;
		error = '';
		try {
			const graph = await getGraph(kb.id, name, d);
			truncated = graph.truncated;
			if (!cy) return;
			if (replace) cy.elements().remove();
			const fresh = elements(graph).filter((el) => cy!.getElementById(String(el.data.id)).empty());
			// An edge needs both ends in the graph.
			cy.add(fresh.filter((el) => el.group === 'nodes'));
			cy.add(
				fresh.filter(
					(el) =>
						el.group === 'edges' &&
						!cy!.getElementById(String(el.data.source)).empty() &&
						!cy!.getElementById(String(el.data.target)).empty()
				)
			);
			empty = cy.nodes().length === 0;
			layout();
		} catch (e) {
			error = e instanceof ApiError ? (e.detail ?? e.title) : String(e);
		} finally {
			busy = false;
		}
	}

	async function select(id: string, name: string) {
		selectedError = '';
		try {
			selected = await getEntity(kb.id, id);
		} catch (e) {
			selected = null;
			selectedError = e instanceof ApiError ? (e.detail ?? e.title) : String(e);
		}
		// The side panel narrows the canvas.
		await tick();
		cy?.resize();
		await load(false, name, 1);
	}

	onMount(async () => {
		const { default: cytoscape } = await import('cytoscape');
		const styles = getComputedStyle(document.documentElement);
		const foreground = styles.getPropertyValue('color') || '#111827';
		cy = cytoscape({
			container,
			minZoom: 0.2,
			maxZoom: 3,
			style: [
				{
					selector: 'node',
					style: {
						'background-color': 'data(color)',
						label: 'data(label)',
						width: 'data(size)',
						height: 'data(size)',
						'font-size': 11,
						color: foreground,
						'text-valign': 'bottom',
						'text-margin-y': 4
					}
				},
				{
					selector: 'node:selected',
					style: { 'border-width': 3, 'border-color': foreground }
				},
				{
					selector: 'edge',
					style: {
						width: 1.5,
						'line-color': '#94a3b8',
						'target-arrow-color': '#94a3b8',
						'target-arrow-shape': 'triangle',
						'curve-style': 'bezier',
						label: 'data(label)',
						'font-size': 8,
						color: '#64748b',
						'text-rotation': 'autorotate'
					}
				}
			]
		});
		cy.on('tap', 'node', (event) => {
			const node = event.target as NodeSingular;
			void select(node.id(), String(node.data('label')));
		});
		await load(true);
	});

	onDestroy(() => cy?.destroy());

	function submit(event: SubmitEvent) {
		event.preventDefault();
		selected = null;
		void load(true);
	}
</script>

<div class="flex flex-col gap-3" data-testid="knowledge-graph">
	{#if !kb.graphExtraction.enabled}
		<p class="rounded-md bg-muted p-3 text-sm">{t('knowledge.graph.disabled')}</p>
	{/if}
	<form class="flex flex-wrap items-end gap-3" onsubmit={submit}>
		<div class="flex min-w-60 flex-1 flex-col gap-1.5">
			<Label for="kb-graph-entity">{t('knowledge.graph.entity')}</Label>
			<Input
				id="kb-graph-entity"
				type="search"
				bind:value={entity}
				placeholder={t('knowledge.graph.entityPlaceholder')}
			/>
		</div>
		<div class="flex w-24 flex-col gap-1.5">
			<Label for="kb-graph-depth">{t('knowledge.graph.depth')}</Label>
			<select
				id="kb-graph-depth"
				class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
				bind:value={depth}
			>
				{#each [0, 1, 2, 3] as d (d)}<option value={d}>{d}</option>{/each}
			</select>
		</div>
		<Button type="submit" disabled={busy}><Search />{t('knowledge.graph.show')}</Button>
	</form>
	{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
	{#if truncated}<p class="text-xs text-muted-foreground">{t('knowledge.graph.truncated')}</p>{/if}

	<div class="flex flex-col gap-3 lg:flex-row">
		<div class="relative h-[60vh] min-h-80 min-w-0 flex-1 overflow-hidden rounded-md border">
			<div bind:this={container} class="h-full w-full" data-testid="knowledge-graph-canvas"></div>
			{#if empty && !busy}
				<p
					class="absolute inset-0 flex items-center justify-center p-6 text-sm text-muted-foreground"
				>
					{t('knowledge.graph.empty')}
				</p>
			{/if}
		</div>
		{#if selected || selectedError}
			<aside
				class="flex max-h-[60vh] w-full flex-col overflow-y-auto rounded-md border lg:w-80"
				data-testid="knowledge-entity"
			>
				<div class="flex items-start justify-between gap-2 border-b p-3">
					<div class="min-w-0">
						<h3 class="truncate font-medium">{selected?.name}</h3>
						{#if selected}
							<p class="text-xs text-muted-foreground">
								{selected.type} · {t('knowledge.graph.mentions', {
									count: String(selected.mentionCount)
								})}
							</p>
						{/if}
					</div>
					<Button
						variant="ghost"
						size="icon"
						aria-label={t('common.close')}
						onclick={() => {
							selected = null;
							selectedError = '';
						}}
					>
						<X />
					</Button>
				</div>
				{#if selectedError}
					<p role="alert" class="p-3 text-sm text-destructive">{selectedError}</p>
				{:else if selected}
					<div class="flex flex-col gap-3 p-3 text-sm">
						{#if selected.description}
							<p class="whitespace-pre-wrap text-muted-foreground">{selected.description}</p>
						{/if}
						{#if selected.relations.length}
							<div>
								<h4 class="mb-1 text-xs font-medium text-muted-foreground uppercase">
									{t('knowledge.graph.relations')}
								</h4>
								<ul class="flex flex-col gap-1">
									{#each selected.relations as relation (relation.id)}
										<li>
											<span class="font-mono text-xs">
												{relation.outgoing ? relation.type : `← ${relation.type}`}
											</span>
											<button
												type="button"
												class="ml-1 underline-offset-2 hover:underline"
												onclick={() => void select(relation.entityId, relation.entityName)}
											>
												{relation.entityName}
											</button>
										</li>
									{/each}
								</ul>
							</div>
						{/if}
						{#if selected.chunks.length}
							<div>
								<h4 class="mb-1 text-xs font-medium text-muted-foreground uppercase">
									{t('knowledge.graph.sources')}
								</h4>
								<ul class="flex flex-col gap-2">
									{#each selected.chunks as chunk (chunk.chunkId)}
										<li class="rounded-md bg-muted/50 p-2">
											<p class="mb-1 truncate text-xs font-medium">
												{chunk.documentTitle ?? t('knowledge.graph.unknownDocument')}
												{#if chunk.page != null}· {t('knowledge.page', {
														page: String(chunk.page)
													})}{/if}
											</p>
											<p class="line-clamp-5 text-xs whitespace-pre-wrap text-muted-foreground">
												{chunk.text}
											</p>
										</li>
									{/each}
								</ul>
							</div>
						{/if}
					</div>
				{/if}
			</aside>
		{/if}
	</div>
</div>

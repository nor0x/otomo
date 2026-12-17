<script lang="ts">
	import { ArrowLeft, Box, Plus } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import AvatarStack from '#lib/components/library/avatar-stack.svelte';
	import { usersOf } from '#lib/components/library/uses.ts';
	import { listAgents, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import {
		getSandboxTemplate,
		listSandboxTemplates,
		queryKeys,
		type SandboxTemplate
	} from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import TemplateEditor from './template-editor.svelte';

	// Settings → Sandbox templates (spec 09 §7): the list, and the editor at `?template=<id>` (`new` for a new one).

	const queryClient = useQueryClient();
	const templates = createQuery(() => ({
		queryKey: queryKeys.templates,
		queryFn: listSandboxTemplates
	}));

	const selectedId = $derived(page.url.searchParams.get('template'));
	let current = $state<{ template: SandboxTemplate; etag: string } | null>(null);
	let loadError = $state('');

	$effect(() => {
		const id = selectedId;
		current = null;
		loadError = '';
		if (!id || id === 'new') return;
		getSandboxTemplate(id).then(
			(result) => {
				if (selectedId === id) current = result;
			},
			(error) => (loadError = error instanceof ApiError ? error.title : String(error))
		);
	});

	const baseImages = $derived([...new Set((templates.data ?? []).map((t) => t.baseImage))]);
	const defaultBaseImage = $derived(
		templates.data?.find((t) => t.isBuiltIn)?.baseImage ?? baseImages[0] ?? ''
	);

	function open(id: string | null) {
		void goto(id ? `/settings/sandbox-templates?template=${id}` : '/settings/sandbox-templates');
	}

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: queryKeys.templates });
	}

	const usingAgents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(false),
		queryFn: () => listAgents()
	}));
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="templates-settings">
	{#if selectedId}
		<div class="flex items-center gap-2">
			<Button
				variant="ghost"
				size="icon"
				aria-label={t('templates.back')}
				onclick={() => open(null)}
			>
				<ArrowLeft />
			</Button>
			<h2 class="text-base font-semibold">
				{selectedId === 'new' ? t('templates.new') : (current?.template.name ?? '')}
			</h2>
			{#if current?.template.isBuiltIn}<Badge>{t('templates.builtIn')}</Badge>{/if}
		</div>
		{#if loadError}
			<p role="alert" class="text-sm text-destructive">{loadError}</p>
		{:else if selectedId === 'new' || current}
			<TemplateEditor
				template={current?.template ?? null}
				etag={current?.etag ?? ''}
				{baseImages}
				{defaultBaseImage}
				onsaved={async (result: { template: SandboxTemplate; etag: string }) => {
					current = result;
					await refresh();
					if (selectedId === 'new') open(result.template.id);
				}}
				ondeleted={async () => {
					await refresh();
					open(null);
				}}
				oncopied={async (copy: SandboxTemplate) => {
					toast.success(t('templates.copied', { name: copy.name }));
					await refresh();
					open(copy.id);
				}}
			/>
		{:else}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	{:else}
		<div class="flex flex-wrap items-start justify-between gap-3">
			<div class="flex flex-col gap-1">
				<h2 class="text-base font-semibold">{t('settings.sandboxTemplates')}</h2>
				<p class="text-sm text-muted-foreground">{t('templates.description.page')}</p>
			</div>
			<Button onclick={() => open('new')}><Plus />{t('templates.new')}</Button>
		</div>
		{#if templates.isError}
			<p role="alert" class="text-sm text-destructive">{templates.error?.message}</p>
		{:else if templates.data}
			<ul class="flex flex-col divide-y rounded-md border">
				{#each templates.data as template (template.id)}
					<li>
						<button
							type="button"
							class="flex w-full items-center gap-3 p-3 text-left hover:bg-muted"
							onclick={() => open(template.id)}
						>
							<Box class="size-4 shrink-0 text-muted-foreground" />
							<span class="flex min-w-0 flex-1 flex-col">
								<span class="truncate font-medium">{template.name}</span>
								<span class="truncate text-xs text-muted-foreground">
									{template.description || template.baseImage}
								</span>
							</span>
							{#if template.isBuiltIn}<Badge>{t('templates.builtIn')}</Badge>{/if}
							<AvatarStack agents={usersOf(usingAgents.data, 'sandboxTemplate', template.id)} />
							<span class="text-xs text-muted-foreground">
								{t('templates.sandboxCount', { count: template.sandboxCount })}
							</span>
						</button>
					</li>
				{/each}
			</ul>
		{/if}
	{/if}
</Card>

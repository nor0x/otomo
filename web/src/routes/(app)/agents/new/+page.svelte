<script lang="ts">
	import { FilePlus, Package, Upload } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import {
		createAgent,
		importAgent,
		listTemplates,
		queryKeys,
		type AgentTemplate
	} from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';

	// "New agent" (spec 05 §7): template gallery, blank agent, import package.
	const queryClient = useQueryClient();
	const templates = createQuery(() => ({ queryKey: queryKeys.templates, queryFn: listTemplates }));

	let dialogOpen = $state(false);
	let chosen = $state<AgentTemplate | null>(null);
	let name = $state('');
	let error = $state('');
	let busy = $state(false);
	let fileInput = $state<HTMLInputElement | null>(null);

	function choose(template: AgentTemplate | null) {
		chosen = template;
		name = template?.name ?? t('agents.gallery.blank');
		error = '';
		dialogOpen = true;
	}

	async function create(event: SubmitEvent) {
		event.preventDefault();
		busy = true;
		error = '';
		try {
			const { agent } = await createAgent({ name: name.trim(), templateKey: chosen?.key ?? null });
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
			dialogOpen = false;
			await goto(`/agents/${agent.id}/settings`);
		} catch (e) {
			error = e instanceof Error ? e.message : String(e);
		} finally {
			busy = false;
		}
	}

	async function onImport(event: Event) {
		const input = event.currentTarget as HTMLInputElement;
		const file = input.files?.[0];
		input.value = '';
		if (!file) return;
		busy = true;
		try {
			const result = await importAgent(file);
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
			if (result.warnings.length) {
				toast.warning(t('agents.gallery.importWarnings', { warnings: result.warnings.join(' ') }), {
					duration: 15_000
				});
			} else {
				toast.success(t('agents.gallery.imported'));
			}
			await goto(`/agents/${result.agentId}/settings`);
		} catch (e) {
			toast.error(e instanceof Error ? e.message : String(e));
		} finally {
			busy = false;
		}
	}
</script>

<PageHeader title={t('agents.gallery.title')} />

<div class="mx-auto flex max-w-5xl flex-col gap-6 p-4 sm:p-6">
	<div class="grid gap-3 sm:grid-cols-2">
		<button type="button" class="text-left" onclick={() => choose(null)} data-testid="blank-agent">
			<Card class="flex h-full items-start gap-3 p-4 transition-colors hover:bg-muted/40">
				<FilePlus class="mt-0.5 size-5 shrink-0 text-muted-foreground" />
				<div class="flex flex-col gap-1">
					<span class="font-medium">{t('agents.gallery.blank')}</span>
					<span class="text-sm text-muted-foreground">{t('agents.gallery.blankDescription')}</span>
				</div>
			</Card>
		</button>
		<button type="button" class="text-left" disabled={busy} onclick={() => fileInput?.click()}>
			<Card class="flex h-full items-start gap-3 p-4 transition-colors hover:bg-muted/40">
				<Upload class="mt-0.5 size-5 shrink-0 text-muted-foreground" />
				<div class="flex flex-col gap-1">
					<span class="font-medium">
						{busy ? t('agents.gallery.importing') : t('agents.gallery.import')}
					</span>
					<span class="text-sm text-muted-foreground">{t('agents.gallery.importDescription')}</span>
				</div>
			</Card>
		</button>
		<input
			bind:this={fileInput}
			type="file"
			accept=".zip,application/zip"
			class="hidden"
			data-testid="import-input"
			onchange={onImport}
		/>
	</div>

	<section class="flex flex-col gap-3">
		<h2 class="flex items-center gap-2 text-sm font-medium text-muted-foreground">
			<Package class="size-4" />{t('agents.gallery.templates')}
		</h2>
		{#if templates.isError}
			<p role="alert" class="text-sm text-destructive">{templates.error?.message}</p>
		{/if}
		<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
			{#each templates.data ?? [] as template (template.key)}
				<li>
					<button
						type="button"
						class="h-full w-full text-left"
						onclick={() => choose(template)}
						data-testid="template-{template.key}"
					>
						<Card class="flex h-full flex-col gap-3 p-4 transition-colors hover:bg-muted/40">
							<div class="flex items-center gap-3">
								<AgentAvatar seed={template.appearance.avatarSeed} size={40} />
								<span class="font-medium">{template.name}</span>
							</div>
							<p class="text-sm text-muted-foreground">{template.description}</p>
							{#if template.requirements.needsSandbox}
								<span class="mt-auto text-xs text-muted-foreground">
									{t('agents.gallery.needsSandbox')}
								</span>
							{/if}
						</Card>
					</button>
				</li>
			{/each}
		</ul>
	</section>
</div>

<Dialog bind:open={dialogOpen} title={t('agents.gallery.create')}>
	<form class="flex flex-col gap-4 p-5" onsubmit={create}>
		<div class="flex items-center gap-3">
			{#if chosen}<AgentAvatar seed={chosen.appearance.avatarSeed} size={40} />{/if}
			<h2 class="text-base font-semibold">{chosen?.name ?? t('agents.gallery.blank')}</h2>
		</div>
		<FormField
			id="new-agent-name"
			label={t('agents.gallery.nameLabel')}
			bind:value={name}
			required
			maxlength={100}
		/>
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (dialogOpen = false)}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={busy || !name.trim()}>{t('agents.gallery.create')}</Button>
		</div>
	</form>
</Dialog>

<script lang="ts">
	import { Check, FilePlus, Upload } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AvatarPicker from '#lib/avatars/avatar-picker.svelte';
	import { Avatomo } from '#lib/avatars/avatomo.ts';
	import { newSeed } from '#lib/avatars/seeds.ts';
	import {
		createAgent,
		getAgent,
		importAgent,
		listTemplates,
		queryKeys,
		saveConfig,
		type AgentTemplate
	} from '#lib/api/agents.ts';
	import { knowledgeQueryKeys, listKnowledgeBases } from '#lib/api/knowledge.ts';
	import { listSkills, skillQueryKeys } from '#lib/api/skills.ts';
	import { session } from '#lib/state/session.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// "New agent" (spec 23 §7.5, spec 05 §7), three steps on one page: what it should do (a template, blank, or an
	// imported package), meeting it (name, description, face), and equipping it (skills, knowledge and the sandbox,
	// optional). Create opens its empty chat, where it greets the user.

	const queryClient = useQueryClient();
	const templates = createQuery(() => ({ queryKey: queryKeys.templates, queryFn: listTemplates }));
	const skills = createQuery(() => ({ queryKey: skillQueryKeys.all, queryFn: listSkills }));
	const bases = createQuery(() => ({
		queryKey: knowledgeQueryKeys.all,
		queryFn: listKnowledgeBases
	}));

	/** The start: a template, `blank`, or nothing chosen yet. */
	let start = $state<AgentTemplate | 'blank' | null>(null);
	let name = $state('');
	let description = $state('');
	let seed = $state('');
	/** Changes when a new start is chosen, so the picker centers the new face. */
	let pickerKey = $state(0);
	let skillIds = $state<string[]>([]);
	let knowledgeBaseIds = $state<string[]>([]);
	/** The user's own sandbox choice; null keeps what the start comes with. */
	let sandboxChoice = $state<boolean | null>(null);
	let error = $state('');
	let busy = $state(false);
	let fileInput = $state<HTMLInputElement | null>(null);
	let meetSection = $state<HTMLElement | null>(null);

	const enabledSkills = $derived((skills.data ?? []).filter((s) => s.enabled));
	const template = $derived(start && start !== 'blank' ? start : null);
	// The server refuses an agent whose features need a sandbox it does not have (spec 05 §6.1), so the template's
	// needs and the picked skills that ship scripts turn the sandbox on and keep it on.
	const scriptSkills = $derived(
		enabledSkills.filter((s) => s.hasScripts && skillIds.includes(s.id)).map((s) => s.name)
	);
	const sandboxRequired = $derived(
		(template?.requirements.needsSandbox ?? false) || scriptSkills.length > 0
	);
	const sandbox = $derived(
		sandboxRequired || (sandboxChoice ?? template?.requirements.needsSandbox ?? false)
	);
	const sandboxEngine = $derived(session.meta?.features.sandbox ?? 'unavailable');

	function choose(choice: AgentTemplate | 'blank') {
		start = choice;
		const template = choice === 'blank' ? null : choice;
		name = template?.name ?? '';
		description = template?.description ?? '';
		seed = template?.appearance.avatarSeed ?? newSeed();
		sandboxChoice = null;
		pickerKey++;
		error = '';
		requestAnimationFrame(() =>
			meetSection?.scrollIntoView({ behavior: 'smooth', block: 'start' })
		);
	}

	function toggle(list: string[], id: string, on: boolean): string[] {
		return on ? [...list, id] : list.filter((x) => x !== id);
	}

	async function create(event: SubmitEvent) {
		event.preventDefault();
		if (!start) return;
		busy = true;
		error = '';
		try {
			const { agent, etag } = await createAgent({
				name: name.trim(),
				description: description.trim() || null,
				appearance: { avatarSeed: seed, color: Avatomo.traits(seed).colors.base },
				templateKey: start === 'blank' ? null : start.key
			});
			// Equip it: a template's config comes from the template, so the chosen skills and knowledge are added to it
			// and the sandbox follows the choice on the page (a template's own setting when the user left it alone).
			const current = etag ? { agent, etag } : await getAgent(agent.id);
			const config = current.agent.currentVersion.config;
			const sandboxEnabled = sandboxRequired || (sandboxChoice ?? config.sandbox.enabled);
			if (
				skillIds.length > 0 ||
				knowledgeBaseIds.length > 0 ||
				sandboxEnabled !== config.sandbox.enabled
			) {
				await saveConfig(
					agent.id,
					current.etag,
					{
						...config,
						skillIds: [...new Set([...config.skillIds, ...skillIds])],
						knowledge: {
							...config.knowledge,
							knowledgeBaseIds: [
								...new Set([...config.knowledge.knowledgeBaseIds, ...knowledgeBaseIds])
							]
						},
						sandbox: { ...config.sandbox, enabled: sandboxEnabled }
					},
					t('agents.new.equipNote')
				);
			}
			await queryClient.invalidateQueries({ queryKey: ['agents'] });
			await goto(`/agents/${agent.id}/threads/new`);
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

	const option = 'h-full w-full rounded-xl text-left outline-offset-2';
	const optionCard = 'flex h-full flex-col gap-3 p-4 transition-colors hover:bg-muted/40';
	const chosenCard = 'border-primary bg-accent/40';
</script>

<PageHeader title={t('agents.gallery.title')} />

<div class="mx-auto flex max-w-5xl flex-col gap-10 p-4 sm:p-6">
	<section class="flex flex-col gap-3" aria-labelledby="new-step-1">
		<h2 id="new-step-1" class="text-base font-semibold">
			<span class="text-muted-foreground">1.</span>
			{t('agents.new.step1')}
		</h2>
		{#if templates.isError}
			<p role="alert" class="text-sm text-destructive">{templates.error?.message}</p>
		{/if}
		<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
			{#each templates.data ?? [] as template (template.key)}
				{@const isChosen = start !== 'blank' && start?.key === template.key}
				<li>
					<button
						type="button"
						class={option}
						aria-pressed={isChosen}
						onclick={() => choose(template)}
						data-testid="template-{template.key}"
					>
						<Card class={cn(optionCard, isChosen && chosenCard)}>
							<div class="flex items-center gap-3">
								<AgentAvatar seed={template.appearance.avatarSeed} size={40} />
								<span class="font-medium">{template.name}</span>
								{#if isChosen}<Check class="ml-auto size-4 text-primary" />{/if}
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
			<li>
				<button
					type="button"
					class={option}
					aria-pressed={start === 'blank'}
					onclick={() => choose('blank')}
					data-testid="blank-agent"
				>
					<Card class={cn(optionCard, 'flex-row items-start', start === 'blank' && chosenCard)}>
						<FilePlus class="mt-0.5 size-5 shrink-0 text-muted-foreground" />
						<div class="flex flex-col gap-1">
							<span class="font-medium">{t('agents.gallery.blank')}</span>
							<span class="text-sm text-muted-foreground">
								{t('agents.gallery.blankDescription')}
							</span>
						</div>
					</Card>
				</button>
			</li>
			<li>
				<button type="button" class={option} disabled={busy} onclick={() => fileInput?.click()}>
					<Card class={cn(optionCard, 'flex-row items-start')}>
						<Upload class="mt-0.5 size-5 shrink-0 text-muted-foreground" />
						<div class="flex flex-col gap-1">
							<span class="font-medium">
								{busy ? t('agents.gallery.importing') : t('agents.gallery.import')}
							</span>
							<span class="text-sm text-muted-foreground">
								{t('agents.gallery.importDescription')}
							</span>
						</div>
					</Card>
				</button>
			</li>
		</ul>
		<input
			bind:this={fileInput}
			type="file"
			accept=".zip,application/zip"
			class="hidden"
			data-testid="import-input"
			onchange={onImport}
		/>
	</section>

	{#if start}
		<form class="flex flex-col gap-10" onsubmit={create}>
			<section
				bind:this={meetSection}
				class="flex scroll-mt-4 flex-col gap-4"
				aria-labelledby="new-step-2"
				data-testid="new-agent-meet"
			>
				<h2 id="new-step-2" class="text-base font-semibold">
					<span class="text-muted-foreground">2.</span>
					{t('agents.new.step2')}
				</h2>
				<div class="grid gap-6 md:grid-cols-[1fr_auto]">
					<div class="flex flex-col gap-4">
						<FormField
							id="new-agent-name"
							label={t('agents.gallery.nameLabel')}
							bind:value={name}
							required
							maxlength={100}
						/>
						<div class="flex flex-col gap-1.5">
							<label for="new-agent-description" class="text-sm font-medium">
								{t('agents.new.description')}
							</label>
							<textarea
								id="new-agent-description"
								bind:value={description}
								maxlength={500}
								rows={3}
								class="rounded-md border border-input bg-surface px-3 py-2 text-sm shadow-xs"
							></textarea>
						</div>
					</div>
					{#key pickerKey}
						<AvatarPicker bind:seed />
					{/key}
				</div>
			</section>

			<section class="flex flex-col gap-4" aria-labelledby="new-step-3">
				<div class="flex flex-col gap-1">
					<h2 id="new-step-3" class="text-base font-semibold">
						<span class="text-muted-foreground">3.</span>
						{t('agents.new.step3')}
					</h2>
					<p class="text-sm text-muted-foreground">{t('agents.new.step3Hint')}</p>
				</div>
				<div class="grid gap-6 md:grid-cols-2">
					<fieldset class="flex flex-col gap-2" data-testid="equip-skills">
						<legend class="mb-2 text-sm font-medium">{t('agents.new.skills')}</legend>
						{#if enabledSkills.length === 0}
							<p class="text-sm text-muted-foreground">{t('agents.new.noSkills')}</p>
						{:else}
							<ul class="flex flex-col divide-y rounded-md border">
								{#each enabledSkills as skill (skill.id)}
									<li>
										<label class="flex cursor-pointer items-start gap-3 p-3 hover:bg-muted/40">
											<input
												type="checkbox"
												class="mt-1 accent-primary"
												checked={skillIds.includes(skill.id)}
												onchange={(e) =>
													(skillIds = toggle(skillIds, skill.id, e.currentTarget.checked))}
											/>
											<span class="flex min-w-0 flex-col gap-0.5">
												<span class="text-sm font-medium">{skill.name}</span>
												<span class="text-xs text-muted-foreground">{skill.description}</span>
											</span>
										</label>
									</li>
								{/each}
							</ul>
						{/if}
					</fieldset>
					<fieldset class="flex flex-col gap-2" data-testid="equip-knowledge">
						<legend class="mb-2 text-sm font-medium">{t('agents.new.knowledge')}</legend>
						{#if (bases.data ?? []).length === 0}
							<p class="text-sm text-muted-foreground">{t('agents.new.noKnowledge')}</p>
						{:else}
							<ul class="flex flex-col divide-y rounded-md border">
								{#each bases.data ?? [] as kb (kb.id)}
									<li>
										<label class="flex cursor-pointer items-start gap-3 p-3 hover:bg-muted/40">
											<input
												type="checkbox"
												class="mt-1 accent-primary"
												checked={knowledgeBaseIds.includes(kb.id)}
												onchange={(e) =>
													(knowledgeBaseIds = toggle(
														knowledgeBaseIds,
														kb.id,
														e.currentTarget.checked
													))}
											/>
											<span class="text-sm font-medium">{kb.name}</span>
										</label>
									</li>
								{/each}
							</ul>
						{/if}
					</fieldset>
				</div>
				<fieldset class="flex flex-col gap-2" data-testid="equip-sandbox">
					<legend class="mb-2 text-sm font-medium">{t('agents.new.sandbox')}</legend>
					<label
						class={cn(
							'flex items-start gap-3 rounded-md border p-3',
							sandboxRequired ? 'cursor-default' : 'cursor-pointer hover:bg-muted/40'
						)}
					>
						<input
							type="checkbox"
							class="mt-1 accent-primary"
							checked={sandbox}
							disabled={sandboxRequired}
							aria-describedby="new-agent-sandbox-help"
							data-testid="new-agent-sandbox"
							onchange={(e) => (sandboxChoice = e.currentTarget.checked)}
						/>
						<span class="flex min-w-0 flex-col gap-0.5">
							<span class="text-sm font-medium">{t('agents.new.sandboxLabel')}</span>
							<span id="new-agent-sandbox-help" class="text-xs text-muted-foreground">
								{t('agents.new.sandboxHelp')}
								{#if template?.requirements.needsSandbox}
									{t('agents.new.sandboxNeededByTemplate', { template: template.name })}
								{/if}
								{#if scriptSkills.length > 0}
									{t('agents.new.sandboxNeededBySkills', { skills: scriptSkills.join(', ') })}
								{/if}
							</span>
						</span>
					</label>
					{#if sandbox && sandboxEngine !== 'available'}
						<p class="text-xs text-muted-foreground" data-testid="new-agent-sandbox-engine">
							{t('agents.new.sandboxNoEngine')}
						</p>
					{/if}
				</fieldset>
			</section>

			{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
			<div class="flex justify-end">
				<Button type="submit" disabled={busy || !name.trim()} data-testid="create-agent">
					{t('agents.gallery.create')}
				</Button>
			</div>
		</form>
	{/if}
</div>

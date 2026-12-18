<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { onMount, untrack } from 'svelte';
	import { Copy, Hammer, KeyRound, Plus, Trash2, TriangleAlert, X } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import {
		buildSandboxTemplate,
		copySandboxTemplate,
		createSandboxTemplate,
		deleteSandboxTemplate,
		envRecord,
		envRows,
		templatePresets,
		updateSandboxTemplate,
		type EnvRow,
		type SandboxTemplate,
		type SandboxTemplateRequest,
		type TemplateBuildFinishedEvent,
		type TemplateBuildLogEvent
	} from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The sandbox template editor (spec 09 §7). Secret values are write-only: the server keeps them in the secret
	// store and only returns a hint. Built-in templates are read-only; "Copy" makes an editable one.

	let {
		template,
		etag,
		baseImages,
		defaultBaseImage,
		onsaved,
		ondeleted,
		oncopied
	}: {
		/** Null for a new template. */
		template: SandboxTemplate | null;
		etag: string;
		/** Base images to suggest. */
		baseImages: string[];
		defaultBaseImage: string;
		onsaved: (result: { template: SandboxTemplate; etag: string }) => void;
		ondeleted: () => void;
		oncopied: (copy: SandboxTemplate) => void;
	} = $props();

	interface SecretRow {
		name: string;
		secretId: string | null;
		hint: string | null;
		value: string;
	}
	interface RepoRow {
		url: string;
		branch: string;
		path: string;
		secretId: string | null;
		hasCredential: boolean;
		token: string;
	}

	const hub = useHub();
	const readOnly = $derived(template?.isBuiltIn ?? false);

	let name = $state('');
	let description = $state('');
	let baseImage = $state('');
	let dockerfile = $state('');
	let setupScript = $state('');
	let startupScript = $state('');
	let env = $state<EnvRow[]>([]);
	let secrets = $state<SecretRow[]>([]);
	let repos = $state<RepoRow[]>([]);
	let saving = $state(false);
	let fieldErrors = $state<string[]>([]);
	let deleteOpen = $state(false);
	let building = $state(false);
	let buildLog = $state<string[]>([]);
	let buildResult = $state<TemplateBuildFinishedEvent | null>(null);

	function load(source: SandboxTemplate | null) {
		name = source?.name ?? '';
		description = source?.description ?? '';
		baseImage = source?.baseImage ?? defaultBaseImage;
		dockerfile = source?.dockerfileFragment ?? '';
		setupScript = source?.setupScript ?? '';
		startupScript = source?.startupScript ?? '';
		env = envRows(source?.envVars);
		secrets = (source?.secretEnvVars ?? []).map((s) => ({
			name: s.name,
			secretId: s.secretId,
			hint: s.hint,
			value: ''
		}));
		repos = (source?.repos ?? []).map((r) => ({
			url: r.url,
			branch: r.branch ?? '',
			path: r.path,
			secretId: r.secretId,
			hasCredential: r.hasCredential,
			token: ''
		}));
		fieldErrors = [];
	}

	$effect(() => {
		const source = template;
		untrack(() => load(source));
	});

	onMount(() => {
		const offLog = hub.on<TemplateBuildLogEvent>('sandboxTemplate.buildLog', (event) => {
			if (event.data.templateId === template?.id) buildLog = [...buildLog, event.data.line];
		});
		const offDone = hub.on<TemplateBuildFinishedEvent>('sandboxTemplate.buildFinished', (event) => {
			if (event.data.templateId !== template?.id) return;
			building = false;
			buildResult = event.data;
		});
		return () => {
			offLog();
			offDone();
		};
	});

	const blank = (text: string) => (text.trim() ? text : null);

	function request(): SandboxTemplateRequest {
		return {
			name: name.trim(),
			description: description.trim(),
			baseImage: baseImage.trim() || null,
			dockerfileFragment: blank(dockerfile),
			setupScript: blank(setupScript),
			startupScript: blank(startupScript),
			envVars: envRecord(env),
			secretEnvVars: Object.fromEntries(
				secrets
					.filter((s) => s.name.trim())
					.map((s) => [
						s.name.trim(),
						s.value ? { value: s.value } : { secretId: s.secretId ?? undefined }
					])
			),
			repos: repos
				.filter((r) => r.url.trim())
				.map((r) => ({
					url: r.url.trim(),
					branch: r.branch.trim() || null,
					path: r.path.trim() || null,
					token: r.token || null,
					secretId: r.token ? null : r.secretId
				}))
		};
	}

	async function save(event: SubmitEvent) {
		event.preventDefault();
		saving = true;
		fieldErrors = [];
		try {
			const result = template
				? await updateSandboxTemplate(template.id, etag, request())
				: await createSandboxTemplate(request());
			toast.success(t('templates.saved'));
			onsaved(result);
		} catch (error) {
			if (error instanceof ApiError) {
				fieldErrors = Object.values(error.errors).flat();
				if (!fieldErrors.length) fieldErrors = [error.detail ?? error.title];
				if (error.status === 412) fieldErrors = [t('templates.conflict')];
			} else {
				fieldErrors = [String(error)];
			}
		} finally {
			saving = false;
		}
	}

	async function remove() {
		if (!template) return;
		try {
			await deleteSandboxTemplate(template.id, etag);
			toast.success(t('templates.deleted'));
			deleteOpen = false;
			ondeleted();
		} catch (error) {
			deleteOpen = false;
			toast.error(error instanceof ApiError ? (error.detail ?? error.title) : String(error));
		}
	}

	async function copy() {
		if (!template) return;
		try {
			oncopied(await copySandboxTemplate(template.id));
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		}
	}

	async function build() {
		if (!template) return;
		building = true;
		buildLog = [];
		buildResult = null;
		try {
			const started = await buildSandboxTemplate(template.id);
			if (started.alreadyRunning) buildLog = [t('templates.buildRunning')];
		} catch (error) {
			building = false;
			toast.error(error instanceof ApiError ? (error.detail ?? error.title) : String(error));
		}
	}

	function applyPreset(key: string) {
		const preset = templatePresets.find((p) => p.key === key);
		if (!preset) return;
		dockerfile = dockerfile.trim()
			? `${dockerfile.trimEnd()}\n${preset.dockerfile}`
			: preset.dockerfile;
	}

	const logText = $derived(
		[...buildLog, ...(buildResult?.error ? [buildResult.error] : [])].join('\n')
	);

	const textarea =
		'w-full rounded-md border border-input bg-surface p-2 font-mono text-xs shadow-xs disabled:opacity-70';
</script>

<form class="flex flex-col gap-5" onsubmit={save} data-testid="template-editor">
	{#if readOnly}
		<div class="flex flex-wrap items-center gap-2 rounded-md border bg-muted/40 p-3 text-sm">
			<span class="flex-1">{t('templates.builtInHelp')}</span>
			<Button size="sm" variant="outline" onclick={copy}><Copy />{t('templates.copy')}</Button>
		</div>
	{/if}

	<fieldset class="grid gap-4 sm:grid-cols-2" disabled={readOnly}>
		<div class="flex flex-col gap-1.5">
			<Label for="template-name">{t('templates.name')}</Label>
			<Input id="template-name" bind:value={name} required maxlength={100} />
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="template-base">{t('templates.baseImage')}</Label>
			<Input
				id="template-base"
				bind:value={baseImage}
				list="template-base-images"
				maxlength={200}
			/>
			<datalist id="template-base-images">
				{#each baseImages as image (image)}<option value={image}></option>{/each}
			</datalist>
		</div>
		<div class="flex flex-col gap-1.5 sm:col-span-2">
			<Label for="template-description">{t('templates.description')}</Label>
			<Input id="template-description" bind:value={description} maxlength={500} />
		</div>
	</fieldset>

	<fieldset class="flex flex-col gap-1.5" disabled={readOnly}>
		<div class="flex flex-wrap items-end justify-between gap-2">
			<Label for="template-dockerfile">{t('templates.dockerfile')}</Label>
			{#if !readOnly}
				<label class="flex items-center gap-2 text-xs text-muted-foreground">
					{t('templates.presets')}
					<select
						class="rounded-md border bg-surface px-2 py-1 text-xs"
						onchange={(event) => {
							applyPreset(event.currentTarget.value);
							event.currentTarget.value = '';
						}}
					>
						<option value="">{t('templates.presetPick')}</option>
						{#each templatePresets as preset (preset.key)}
							<option value={preset.key}>{preset.label}</option>
						{/each}
					</select>
				</label>
			{/if}
		</div>
		<p class="text-xs text-muted-foreground">{t('templates.dockerfileHelp')}</p>
		<textarea
			id="template-dockerfile"
			class={textarea}
			rows="6"
			spellcheck="false"
			bind:value={dockerfile}></textarea>
	</fieldset>

	<fieldset class="grid gap-4 md:grid-cols-2" disabled={readOnly}>
		<div class="flex flex-col gap-1.5">
			<Label for="template-setup">{t('templates.setupScript')}</Label>
			<p class="text-xs text-muted-foreground">{t('templates.setupHelp')}</p>
			<textarea
				id="template-setup"
				class={textarea}
				rows="8"
				spellcheck="false"
				bind:value={setupScript}></textarea>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="template-startup">{t('templates.startupScript')}</Label>
			<p class="text-xs text-muted-foreground">{t('templates.startupHelp')}</p>
			<textarea
				id="template-startup"
				class={textarea}
				rows="8"
				spellcheck="false"
				bind:value={startupScript}></textarea>
		</div>
	</fieldset>

	<fieldset class="flex flex-col gap-2" disabled={readOnly}>
		<legend class="mb-1 text-sm font-medium">{t('templates.envVars')}</legend>
		{#each env as row, i (i)}
			<div class="flex gap-2">
				<Input
					class="w-1/3 font-mono"
					placeholder="NAME"
					aria-label={t('templates.envName')}
					bind:value={row.name}
				/>
				<Input
					class="flex-1 font-mono"
					aria-label={t('templates.envValue')}
					bind:value={row.value}
				/>
				<Button
					variant="ghost"
					size="icon"
					aria-label={t('templates.remove')}
					onclick={() => (env = env.filter((_, j) => j !== i))}
				>
					<X />
				</Button>
			</div>
		{/each}
		{#if !readOnly}
			<div>
				<Button size="sm" variant="ghost" onclick={() => (env = [...env, { name: '', value: '' }])}>
					<Plus />{t('templates.addEnv')}
				</Button>
			</div>
		{/if}
	</fieldset>

	<fieldset class="flex flex-col gap-2" disabled={readOnly}>
		<legend class="mb-1 text-sm font-medium">{t('templates.secrets')}</legend>
		<!-- Spec 09 §8: say next to the picker that the values are visible in the container. -->
		<p
			class="flex items-start gap-2 rounded-md border border-status-waiting/50 bg-status-waiting/10 p-2 text-xs"
			data-testid="secret-visibility-warning"
		>
			<TriangleAlert class="mt-0.5 size-4 shrink-0 text-status-waiting" />
			{t('templates.secretsWarning')}
		</p>
		{#each secrets as row, i (i)}
			<div class="flex gap-2">
				<Input
					class="w-1/3 font-mono"
					placeholder="GITHUB_TOKEN"
					aria-label={t('templates.secretName')}
					bind:value={row.name}
				/>
				<Input
					class="flex-1"
					type="password"
					autocomplete="off"
					aria-label={t('templates.secretValue')}
					placeholder={row.secretId
						? t('templates.secretKept', { hint: row.hint ?? '' })
						: t('templates.secretValue')}
					bind:value={row.value}
				/>
				<Button
					variant="ghost"
					size="icon"
					aria-label={t('templates.remove')}
					onclick={() => (secrets = secrets.filter((_, j) => j !== i))}
				>
					<X />
				</Button>
			</div>
		{/each}
		{#if !readOnly}
			<div>
				<Button
					size="sm"
					variant="ghost"
					onclick={() =>
						(secrets = [...secrets, { name: '', secretId: null, hint: null, value: '' }])}
				>
					<KeyRound />{t('templates.addSecret')}
				</Button>
			</div>
		{/if}
	</fieldset>

	<fieldset class="flex flex-col gap-2" disabled={readOnly}>
		<legend class="mb-1 text-sm font-medium">{t('templates.repos')}</legend>
		<p class="text-xs text-muted-foreground">{t('templates.reposHelp')}</p>
		{#each repos as row, i (i)}
			<div class="grid gap-2 rounded-md border p-2 sm:grid-cols-[2fr_1fr_1fr_auto]">
				<Input
					placeholder="https://github.com/org/repo.git"
					aria-label={t('templates.repoUrl')}
					bind:value={row.url}
				/>
				<Input placeholder="main" aria-label={t('templates.repoBranch')} bind:value={row.branch} />
				<Input placeholder="repo" aria-label={t('templates.repoPath')} bind:value={row.path} />
				<Button
					variant="ghost"
					size="icon"
					aria-label={t('templates.remove')}
					onclick={() => (repos = repos.filter((_, j) => j !== i))}
				>
					<X />
				</Button>
				<Input
					class="sm:col-span-3"
					type="password"
					autocomplete="off"
					aria-label={t('templates.repoToken')}
					placeholder={row.hasCredential ? t('templates.repoTokenKept') : t('templates.repoToken')}
					bind:value={row.token}
				/>
			</div>
		{/each}
		{#if !readOnly}
			<div>
				<Button
					size="sm"
					variant="ghost"
					onclick={() =>
						(repos = [
							...repos,
							{ url: '', branch: '', path: '', secretId: null, hasCredential: false, token: '' }
						])}
				>
					<Plus />{t('templates.addRepo')}
				</Button>
			</div>
		{/if}
	</fieldset>

	{#if fieldErrors.length}
		<ul role="alert" class="flex flex-col gap-0.5 text-sm text-destructive">
			{#each fieldErrors as message (message)}<li>{message}</li>{/each}
		</ul>
	{/if}

	<div class="flex flex-wrap items-center gap-2">
		{#if !readOnly}
			<Button type="submit" disabled={saving}>
				{saving ? t('agents.editor.saving') : t('agents.editor.save')}
			</Button>
		{/if}
		{#if template}
			<Button variant="outline" disabled={building} onclick={build}>
				<Hammer />{t('templates.build')}
			</Button>
			{#if !readOnly}
				<Button variant="ghost" onclick={copy}><Copy />{t('templates.copy')}</Button>
				<span class="flex-1"></span>
				<Button variant="ghost" class="text-destructive" onclick={() => (deleteOpen = true)}>
					<Trash2 />{t('templates.delete')}
				</Button>
			{/if}
		{/if}
	</div>

	{#if building || buildLog.length || buildResult}
		<section class="flex flex-col gap-2" aria-label={t('templates.buildLog')}>
			<div class="flex items-center gap-2 text-sm font-medium">
				{t('templates.buildLog')}
				{#if building}
					<Badge>{t('templates.building')}</Badge>
				{:else if buildResult?.ok}
					<Badge data-testid="build-result">{t('templates.buildOk')}</Badge>
				{:else if buildResult}
					<Badge class="text-destructive" data-testid="build-result">
						{t('templates.buildFailed')}
					</Badge>
				{/if}
			</div>
			<pre
				{@attach scrollable}
				class="max-h-72 overflow-auto rounded-md bg-[#0b0d12] p-2 font-mono text-xs whitespace-pre-wrap text-white/90"
				data-testid="build-log">{logText}</pre>
		</section>
	{/if}
</form>

<Dialog bind:open={deleteOpen} title={t('templates.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('templates.deleteTitle')}</h2>
		<p class="text-sm">{t('templates.deleteBody')}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" onclick={remove}>{t('templates.delete')}</Button>
		</div>
	</div>
</Dialog>

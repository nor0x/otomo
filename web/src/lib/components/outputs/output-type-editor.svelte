<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { untrack } from 'svelte';
	import { Copy, FileArchive, Trash2, Upload, X } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery } from '@tanstack/svelte-query';
	import {
		copyOutputType,
		createOutputType,
		deleteOutputType,
		maxRetriesLimit,
		needsArtifactDelivery,
		parseMimeTypes,
		previewContract,
		removeOutputTemplate,
		schemaProblem,
		supportsJsonSchema,
		updateOutputType,
		uploadOutputTemplate,
		type OutputDelivery,
		type OutputKind,
		type OutputType,
		type OutputTypeRequest,
		type OutputTypeWithEtag
	} from '#lib/api/output-types.ts';
	import { formatBytes, outputKinds } from '#lib/api/artifacts.ts';
	import { listSkills, skillQueryKeys } from '#lib/api/skills.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The output type editor (spec 14 §7): kind, delivery, contract with a preview of the final prompt section, JSON
	// schema with validation, template upload, skill, allowed MIME types and retries. Built-ins are read-only; "Copy"
	// makes an editable one. The template can be uploaded once the type is saved (it needs the type's ETag).

	let {
		type,
		etag,
		onsaved,
		ondeleted,
		oncopied
	}: {
		/** Null for a new type. */
		type: OutputType | null;
		etag: string;
		onsaved: (result: OutputTypeWithEtag) => void;
		ondeleted: () => void;
		oncopied: (copy: OutputTypeWithEtag) => void;
	} = $props();

	const readOnly = $derived(type?.isBuiltIn ?? false);
	const skills = createQuery(() => ({ queryKey: skillQueryKeys.all, queryFn: listSkills }));

	let name = $state('');
	let kind = $state<OutputKind>('Markdown');
	let description = $state('');
	let contract = $state('');
	let jsonSchema = $state('');
	let skillId = $state('');
	let delivery = $state<OutputDelivery>('Message');
	let autoPublishMessage = $state(false);
	let validateJsonSchema = $state(false);
	let mimeTypes = $state('');
	let maxRetries = $state(2);
	let currentEtag = $state('');
	let saving = $state(false);
	let fieldErrors = $state<string[]>([]);
	let deleteOpen = $state(false);
	let uploading = $state(false);
	let preview = $state('');
	let previewError = $state('');

	// Loads the fields once per type (the parent remounts the editor for another type). A template upload updates
	// `type` but keeps unsaved edits.
	$effect(() => {
		void type?.id;
		untrack(() => {
			const source = type;
			const tag = etag;
			name = source?.name ?? '';
			kind = source?.kind ?? 'Markdown';
			description = source?.description ?? '';
			contract = source?.contract ?? '';
			jsonSchema = source?.jsonSchema ?? '';
			skillId = source?.skillId ?? '';
			delivery = source?.validation.delivery ?? 'Message';
			autoPublishMessage = source?.validation.autoPublishMessage ?? false;
			validateJsonSchema = source?.validation.validateJsonSchema ?? false;
			mimeTypes = (source?.validation.allowedMimeTypes ?? []).join(', ');
			maxRetries = source?.validation.maxRetries ?? 2;
			currentEtag = tag;
			fieldErrors = [];
		});
	});

	// Kinds that are files always use Artifact delivery.
	$effect(() => {
		if (needsArtifactDelivery(kind) && delivery !== 'Artifact') delivery = 'Artifact';
	});

	const schemaSupported = $derived(supportsJsonSchema(kind));
	const schemaError = $derived.by(() => {
		const problem = schemaSupported ? schemaProblem(jsonSchema) : null;
		return problem === 'not_an_object' ? t('outputTypes.schema.notObject') : problem;
	});

	function request(): OutputTypeRequest {
		return {
			name: name.trim(),
			kind,
			description: description.trim() || null,
			contract: contract.trim() || null,
			jsonSchema: schemaSupported && jsonSchema.trim() ? jsonSchema.trim() : null,
			skillId: skillId || null,
			validation: {
				delivery,
				autoPublishMessage: delivery === 'Message' && autoPublishMessage,
				validateJsonSchema: schemaSupported && validateJsonSchema,
				allowedMimeTypes: delivery === 'Artifact' ? parseMimeTypes(mimeTypes) : [],
				maxRetries: Math.min(maxRetriesLimit, Math.max(0, Math.round(maxRetries)))
			}
		};
	}

	// The preview of the prompt section follows the draft (rendered by the server's context builder).
	$effect(() => {
		const draft = request();
		const id = type?.id;
		const timer = setTimeout(() => {
			previewContract(draft, id).then(
				(text) => {
					preview = text;
					previewError = '';
				},
				(error) => (previewError = error instanceof ApiError ? error.title : String(error))
			);
		}, 300);
		return () => clearTimeout(timer);
	});

	function problems(error: unknown): string[] {
		if (!(error instanceof ApiError)) return [String(error)];
		if (error.status === 412) return [t('outputTypes.conflict')];
		const list = Object.values(error.errors).flat();
		return list.length ? list : [error.detail ?? error.title];
	}

	async function save(event: SubmitEvent) {
		event.preventDefault();
		if (schemaError) return;
		saving = true;
		fieldErrors = [];
		try {
			const result = type
				? await updateOutputType(type.id, currentEtag, request())
				: await createOutputType(request());
			toast.success(t('outputTypes.saved'));
			currentEtag = result.etag;
			onsaved(result);
		} catch (error) {
			fieldErrors = problems(error);
		} finally {
			saving = false;
		}
	}

	async function remove() {
		if (!type) return;
		try {
			await deleteOutputType(type.id);
			toast.success(t('outputTypes.deleted'));
			deleteOpen = false;
			ondeleted();
		} catch (error) {
			deleteOpen = false;
			toast.error(error instanceof ApiError ? (error.detail ?? error.title) : String(error));
		}
	}

	async function copy() {
		if (!type) return;
		try {
			oncopied(await copyOutputType(type.id));
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		}
	}

	async function upload(file: File | undefined) {
		if (!type || !file) return;
		uploading = true;
		try {
			const result = await uploadOutputTemplate(type.id, currentEtag, file);
			currentEtag = result.etag;
			toast.success(t('outputTypes.template.uploaded'));
			onsaved(result);
		} catch (error) {
			toast.error(problems(error).join(' '));
		} finally {
			uploading = false;
		}
	}

	async function removeTemplate() {
		if (!type) return;
		try {
			const result = await removeOutputTemplate(type.id, currentEtag);
			currentEtag = result.etag;
			onsaved(result);
		} catch (error) {
			toast.error(problems(error).join(' '));
		}
	}

	const textarea =
		'w-full rounded-md border border-input bg-surface p-2 font-mono text-xs shadow-xs disabled:opacity-70';
	const select = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';
</script>

<form class="flex flex-col gap-5" onsubmit={save} data-testid="output-type-editor">
	{#if readOnly}
		<div class="flex flex-wrap items-center gap-2 rounded-md border bg-muted/40 p-3 text-sm">
			<span class="flex-1">{t('outputTypes.builtInHelp')}</span>
			<Button size="sm" variant="outline" onclick={copy}><Copy />{t('outputTypes.copy')}</Button>
		</div>
	{/if}

	<fieldset class="grid gap-4 sm:grid-cols-2" disabled={readOnly}>
		<div class="flex flex-col gap-1.5">
			<Label for="output-name">{t('outputTypes.name')}</Label>
			<Input id="output-name" bind:value={name} required maxlength={100} />
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="output-kind">{t('outputTypes.kind')}</Label>
			<select id="output-kind" class={select} bind:value={kind}>
				{#each outputKinds as k (k)}
					<option value={k}>{t(`artifacts.kind.${k}`)}</option>
				{/each}
			</select>
		</div>
		<div class="flex flex-col gap-1.5 sm:col-span-2">
			<Label for="output-description">{t('outputTypes.descriptionField')}</Label>
			<Input id="output-description" bind:value={description} maxlength={500} />
		</div>
	</fieldset>

	<fieldset class="flex flex-col gap-2" disabled={readOnly}>
		<legend class="mb-1 text-sm font-medium">{t('outputTypes.delivery')}</legend>
		<label class="flex items-start gap-2 text-sm">
			<input
				type="radio"
				name="delivery"
				value="Message"
				class="mt-1"
				bind:group={delivery}
				disabled={needsArtifactDelivery(kind)}
			/>
			<span>
				<span class="font-medium">{t('outputTypes.delivery.Message')}</span>
				<span class="block text-xs text-muted-foreground">
					{needsArtifactDelivery(kind)
						? t('outputTypes.delivery.filesOnly')
						: t('outputTypes.delivery.MessageHelp')}
				</span>
			</span>
		</label>
		<label class="flex items-start gap-2 text-sm">
			<input type="radio" name="delivery" value="Artifact" class="mt-1" bind:group={delivery} />
			<span>
				<span class="font-medium">{t('outputTypes.delivery.Artifact')}</span>
				<span class="block text-xs text-muted-foreground">
					{t('outputTypes.delivery.ArtifactHelp')}
				</span>
			</span>
		</label>
		{#if delivery === 'Message'}
			<label class="ml-6 flex items-center gap-2 text-sm">
				<input type="checkbox" bind:checked={autoPublishMessage} />
				{t('outputTypes.autoPublish')}
			</label>
		{/if}
	</fieldset>

	<fieldset class="flex flex-col gap-1.5" disabled={readOnly}>
		<Label for="output-contract">{t('outputTypes.contract')}</Label>
		<p class="text-xs text-muted-foreground">{t('outputTypes.contractHelp')}</p>
		<textarea id="output-contract" class={textarea} rows="8" maxlength={20000} bind:value={contract}
		></textarea>
	</fieldset>

	{#if schemaSupported}
		<fieldset class="flex flex-col gap-1.5" disabled={readOnly}>
			<Label for="output-schema">{t('outputTypes.schema')}</Label>
			<p class="text-xs text-muted-foreground">{t('outputTypes.schemaHelp')}</p>
			<textarea
				id="output-schema"
				class={textarea}
				rows="8"
				spellcheck="false"
				aria-invalid={schemaError ? true : undefined}
				aria-describedby={schemaError ? 'output-schema-error' : undefined}
				bind:value={jsonSchema}></textarea>
			{#if schemaError}
				<p id="output-schema-error" role="alert" class="text-xs text-destructive">
					{t('outputTypes.schema.invalid', { error: schemaError })}
				</p>
			{/if}
			<label class="flex items-center gap-2 text-sm">
				<input type="checkbox" bind:checked={validateJsonSchema} />
				{t('outputTypes.validateSchema')}
			</label>
		</fieldset>
	{/if}

	<fieldset class="grid gap-4 sm:grid-cols-2" disabled={readOnly}>
		<div class="flex flex-col gap-1.5">
			<Label for="output-skill">{t('outputTypes.skill')}</Label>
			<select id="output-skill" class={select} bind:value={skillId}>
				<option value="">{t('outputTypes.noSkill')}</option>
				{#each skills.data ?? [] as skill (skill.id)}
					<option value={skill.id}>{skill.name}</option>
				{/each}
			</select>
			<p class="text-xs text-muted-foreground">{t('outputTypes.skillHelp')}</p>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="output-retries">{t('outputTypes.retries')}</Label>
			<Input
				id="output-retries"
				type="number"
				min={0}
				max={maxRetriesLimit}
				bind:value={maxRetries}
			/>
			<p class="text-xs text-muted-foreground">
				{t('outputTypes.retriesHelp', { max: maxRetriesLimit })}
			</p>
		</div>
		{#if delivery === 'Artifact'}
			<div class="flex flex-col gap-1.5 sm:col-span-2">
				<Label for="output-mime">{t('outputTypes.mimeTypes')}</Label>
				<Input
					id="output-mime"
					class="font-mono"
					placeholder="image/png, application/pdf"
					bind:value={mimeTypes}
				/>
				<p class="text-xs text-muted-foreground">{t('outputTypes.mimeTypesHelp')}</p>
			</div>
		{/if}
	</fieldset>

	<section class="flex flex-col gap-2" aria-labelledby="output-template-title">
		<h3 id="output-template-title" class="text-sm font-medium">{t('outputTypes.template')}</h3>
		<p class="text-xs text-muted-foreground">{t('outputTypes.templateHelp')}</p>
		{#if type?.template}
			<div
				class="flex flex-wrap items-center gap-2 rounded-md border p-2 text-sm"
				data-testid="output-template"
			>
				<FileArchive class="size-4 text-muted-foreground" />
				<span class="font-mono">{type.template.fileName}</span>
				<span class="text-xs text-muted-foreground">
					{formatBytes(type.template.sizeBytes)} → <code>{type.template.path}</code>
				</span>
				<span class="flex-1"></span>
				{#if !readOnly}
					<Button variant="ghost" size="sm" onclick={removeTemplate}>
						<X />{t('outputTypes.template.remove')}
					</Button>
				{/if}
			</div>
		{/if}
		{#if !type}
			<p class="text-xs text-muted-foreground">{t('outputTypes.template.saveFirst')}</p>
		{:else if !readOnly}
			<label
				class="flex w-fit cursor-pointer items-center gap-2 rounded-md border px-3 py-1.5 text-sm hover:bg-muted"
			>
				<Upload class="size-4" />
				{type.template ? t('outputTypes.template.replace') : t('outputTypes.template.upload')}
				<input
					type="file"
					accept=".zip,application/zip"
					class="sr-only"
					disabled={uploading}
					data-testid="output-template-input"
					onchange={(e) => {
						void upload(e.currentTarget.files?.[0]);
						e.currentTarget.value = '';
					}}
				/>
			</label>
		{/if}
	</section>

	<section class="flex flex-col gap-1.5" aria-labelledby="output-preview-title">
		<h3 id="output-preview-title" class="text-sm font-medium">{t('outputTypes.preview')}</h3>
		<p class="text-xs text-muted-foreground">{t('outputTypes.previewHelp')}</p>
		{#if previewError}
			<p role="alert" class="text-xs text-destructive">{previewError}</p>
		{/if}
		<pre
			{@attach scrollable}
			class="max-h-80 overflow-auto rounded-md border bg-muted/40 p-3 text-xs whitespace-pre-wrap"
			data-testid="output-contract-preview">{preview}</pre>
	</section>

	{#if type && type.usedBy.length + type.usedByJobs.length > 0}
		<p class="text-sm text-muted-foreground" data-testid="output-type-used-by">
			{t('outputTypes.usedBy', { names: [...type.usedBy, ...type.usedByJobs].join(', ') })}
		</p>
	{/if}

	{#if fieldErrors.length}
		<ul role="alert" class="flex flex-col gap-1 text-sm text-destructive">
			{#each fieldErrors as error, i (i)}<li>{error}</li>{/each}
		</ul>
	{/if}

	{#if !readOnly}
		<div class="flex flex-wrap items-center gap-2">
			<Button type="submit" disabled={saving || !!schemaError}>{t('outputTypes.save')}</Button>
			{#if type}
				<Button variant="outline" onclick={copy}><Copy />{t('outputTypes.copy')}</Button>
				<span class="flex-1"></span>
				<Button variant="ghost" class="text-destructive" onclick={() => (deleteOpen = true)}>
					<Trash2 />{t('outputTypes.delete')}
				</Button>
			{/if}
		</div>
	{/if}
</form>

<Dialog bind:open={deleteOpen} title={t('outputTypes.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('outputTypes.deleteTitle')}</h2>
		<p class="text-sm">{t('outputTypes.deleteBody', { name: type?.name ?? '' })}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" onclick={remove}>{t('outputTypes.delete')}</Button>
		</div>
	</div>
</Dialog>

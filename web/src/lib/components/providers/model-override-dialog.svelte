<script lang="ts">
	import { untrack } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { useQueryClient } from '@tanstack/svelte-query';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import { updateModel, type ModelCapability, type ModelInfo } from '#lib/api/providers.ts';
	import { t } from '#lib/i18n/t.ts';
	import { capabilityLabel } from './provider-ui.ts';

	/** Manual overrides for one model (spec 04 §4: `Source = Manual`). */
	let { open = $bindable(false), model }: { open?: boolean; model: ModelInfo | null } = $props();

	const queryClient = useQueryClient();

	let displayName = $state('');
	let contextWindow = $state<string | number | null>('');
	let maxOutputTokens = $state<string | number | null>('');
	let inputPrice = $state<string | number | null>('');
	let outputPrice = $state<string | number | null>('');
	let cachedInputPrice = $state<string | number | null>('');
	let embeddingDimensions = $state<string | number | null>('');
	let flags = $state<Record<ModelCapability, boolean>>({
		tools: false,
		vision: false,
		reasoning: false,
		embedding: false
	});
	let error = $state('');
	let saving = $state(false);

	$effect(() => {
		if (open) untrack(reset);
	});

	function reset() {
		if (!model) return;
		displayName = model.displayName;
		contextWindow = model.contextWindow ?? '';
		maxOutputTokens = model.maxOutputTokens ?? '';
		inputPrice = model.inputPricePerMTokUsd ?? '';
		outputPrice = model.outputPricePerMTokUsd ?? '';
		cachedInputPrice = model.cachedInputPricePerMTokUsd ?? '';
		embeddingDimensions = model.embeddingDimensions ?? '';
		flags = {
			tools: model.supportsTools,
			vision: model.supportsVision,
			reasoning: model.supportsReasoning,
			embedding: model.isEmbedding
		};
		error = '';
	}

	function numberOrNull(value: string | number | null): number | null {
		if (value === null || value === '') return null;
		const parsed = Number(value);
		return Number.isFinite(parsed) ? parsed : null;
	}

	async function onSubmit(event: SubmitEvent) {
		event.preventDefault();
		if (!model) return;
		saving = true;
		error = '';
		try {
			await updateModel(model.connectionId, model.modelId, {
				displayName: displayName.trim() || null,
				contextWindow: numberOrNull(contextWindow),
				maxOutputTokens: numberOrNull(maxOutputTokens),
				inputPricePerMTokUsd: numberOrNull(inputPrice),
				outputPricePerMTokUsd: numberOrNull(outputPrice),
				cachedInputPricePerMTokUsd: numberOrNull(cachedInputPrice),
				embeddingDimensions: numberOrNull(embeddingDimensions),
				supportsTools: flags.tools,
				supportsVision: flags.vision,
				supportsReasoning: flags.reasoning,
				isEmbedding: flags.embedding
			});
			await queryClient.invalidateQueries({ queryKey: ['models'] });
			toast.success(t('models.saved'));
			open = false;
		} catch (e) {
			error = e instanceof Error ? e.message : String(e);
		} finally {
			saving = false;
		}
	}

	const capabilityNames: ModelCapability[] = ['tools', 'vision', 'reasoning', 'embedding'];
</script>

<Dialog
	bind:open
	title={t('models.override.title', { name: model?.displayName ?? '' })}
	class="max-h-[80vh] overflow-y-auto"
>
	{#if model}
		<form class="flex flex-col gap-4 p-5" onsubmit={onSubmit}>
			<div class="flex flex-col gap-1">
				<h2 class="text-base font-semibold">
					{t('models.override.title', { name: model.displayName })}
				</h2>
				<p class="font-mono text-xs text-muted-foreground">{model.modelId}</p>
				<p class="text-xs text-muted-foreground">{t('models.override.hint')}</p>
			</div>

			<FormField
				id="model-display-name"
				label={t('models.field.displayName')}
				bind:value={displayName}
				maxlength={200}
			/>
			<div class="grid gap-4 sm:grid-cols-2">
				<FormField
					id="model-context"
					label={t('models.field.contextWindow')}
					type="number"
					min="1"
					bind:value={contextWindow}
				/>
				<FormField
					id="model-max-output"
					label={t('models.field.maxOutputTokens')}
					type="number"
					min="1"
					bind:value={maxOutputTokens}
				/>
				<FormField
					id="model-input-price"
					label={t('models.field.inputPrice')}
					type="number"
					min="0"
					step="any"
					bind:value={inputPrice}
				/>
				<FormField
					id="model-output-price"
					label={t('models.field.outputPrice')}
					type="number"
					min="0"
					step="any"
					bind:value={outputPrice}
				/>
				<FormField
					id="model-cached-price"
					label={t('models.field.cachedInputPrice')}
					type="number"
					min="0"
					step="any"
					bind:value={cachedInputPrice}
				/>
				<FormField
					id="model-embedding-dimensions"
					label={t('models.field.embeddingDimensions')}
					type="number"
					min="1"
					bind:value={embeddingDimensions}
				/>
			</div>

			<fieldset class="flex flex-wrap gap-4">
				<legend class="mb-2 text-sm font-medium">{t('models.column.capabilities')}</legend>
				{#each capabilityNames as capability (capability)}
					<label class="flex items-center gap-2 text-sm">
						<input type="checkbox" class="accent-primary" bind:checked={flags[capability]} />
						{t(capabilityLabel(capability))}
					</label>
				{/each}
			</fieldset>

			{#if error}
				<p role="alert" class="rounded-md bg-destructive/10 p-3 text-sm text-destructive">
					{error}
				</p>
			{/if}

			<div class="flex justify-end gap-2">
				<Button variant="ghost" onclick={() => (open = false)}>{t('providers.cancel')}</Button>
				<Button type="submit" disabled={saving}>{t('providers.save')}</Button>
			</div>
		</form>
	{/if}
</Dialog>

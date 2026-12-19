<script lang="ts">
	import { toast } from 'svelte-sonner';
	import { Download } from '@lucide/svelte';
	import { exportPack, type Pack } from '#lib/api/home-packs.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { isName, isSemVer, toName } from '#lib/home/pack-sharing.ts';
	import { t } from '#lib/i18n/t.ts';

	// Exporting the local pack (spec 26 §6.9): it becomes a pack of its own, so it needs a name, an author ID and a
	// version; the chosen designs come with the themes, script blocks and assets they use.

	let { open = $bindable(false), pack }: { open?: boolean; pack: Pack } = $props();

	const designs = $derived(pack.items.filter((i) => i.kind === 'design'));

	let title = $state('');
	let name = $state('');
	let nameEdited = $state(false);
	let author = $state('');
	let version = $state('1.0.0');
	let license = $state('');
	let description = $state('');
	let chosen = $state<string[]>([]);
	let busy = $state(false);

	const effectiveName = $derived(nameEdited ? name : toName(title));
	const valid = $derived(isName(effectiveName) && isName(author) && isSemVer(version));

	function toggle(design: string, on: boolean) {
		chosen = on ? [...chosen, design] : chosen.filter((d) => d !== design);
	}

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		if (!valid) return;
		busy = true;
		try {
			await exportPack(pack.id, {
				name: effectiveName,
				title: title.trim() || undefined,
				author,
				version,
				license: license.trim() || undefined,
				description: description.trim() || undefined,
				items: chosen
			});
			open = false;
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('settings.home.share.exportTitle')} class="max-h-[80vh] overflow-y-auto">
	<form class="flex flex-col gap-4 p-5" onsubmit={submit} data-testid="home-pack-export">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.home.share.exportTitle')}</h2>
			<p class="text-sm text-muted-foreground">{t('settings.home.share.exportBody')}</p>
		</div>
		<div class="grid gap-3 sm:grid-cols-2">
			<div class="flex flex-col gap-1.5">
				<Label for="pack-export-title">{t('settings.home.share.title')}</Label>
				<Input id="pack-export-title" bind:value={title} maxlength={100} required />
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="pack-export-name">{t('settings.home.share.name')}</Label>
				<Input
					id="pack-export-name"
					value={effectiveName}
					oninput={(event: Event & { currentTarget: HTMLInputElement }) => {
						nameEdited = true;
						name = event.currentTarget.value;
					}}
					maxlength={40}
					aria-invalid={effectiveName !== '' && !isName(effectiveName)}
				/>
				<span class="text-xs text-muted-foreground">{t('settings.home.share.nameHint')}</span>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="pack-export-author">{t('settings.home.share.author')}</Label>
				<Input
					id="pack-export-author"
					bind:value={author}
					maxlength={40}
					required
					aria-invalid={author !== '' && !isName(author)}
				/>
				<span class="text-xs text-muted-foreground">{t('settings.home.share.nameHint')}</span>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="pack-export-version">{t('settings.home.share.versionLabel')}</Label>
				<Input
					id="pack-export-version"
					bind:value={version}
					maxlength={64}
					required
					aria-invalid={!isSemVer(version)}
				/>
				<span class="text-xs text-muted-foreground">{t('settings.home.share.versionHint')}</span>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="pack-export-license">{t('settings.home.share.license')}</Label>
				<Input id="pack-export-license" bind:value={license} maxlength={64} placeholder="MIT" />
			</div>
			<div class="flex flex-col gap-1.5 sm:col-span-2">
				<Label for="pack-export-description">{t('settings.home.share.description')}</Label>
				<Input id="pack-export-description" bind:value={description} maxlength={500} />
			</div>
		</div>
		{#if designs.length}
			<fieldset class="flex flex-col gap-1.5">
				<legend class="mb-1 text-sm font-medium">{t('settings.home.share.designs')}</legend>
				<p class="text-xs text-muted-foreground">
					{chosen.length ? '' : t('settings.home.share.allDesigns')}
				</p>
				{#each designs as design (design.name)}
					<label class="flex items-center gap-2 text-sm">
						<input
							type="checkbox"
							value={design.name}
							checked={chosen.includes(design.name)}
							onchange={(event: Event & { currentTarget: HTMLInputElement }) =>
								toggle(design.name, event.currentTarget.checked)}
						/>
						{design.title}
					</label>
				{/each}
			</fieldset>
		{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" type="button" onclick={() => (open = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={!valid || busy} data-testid="home-pack-export-download">
				<Download />{t('settings.home.share.download')}
			</Button>
		</div>
	</form>
</Dialog>

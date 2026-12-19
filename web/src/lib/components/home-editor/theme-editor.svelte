<script lang="ts">
	import { RotateCcw, Upload } from '@lucide/svelte';
	import type { HomeCatalog } from '#lib/api/home.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import {
		minimumContrast,
		resolveVars,
		themeContrast,
		toRgb,
		tokensFor,
		type Scheme
	} from '#lib/home/contrast.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The theme editor (spec 26 §6.4): the theme's tokens with color pickers, live contrast badges for the checked
	// pairs, fonts from the pack or the built-in ones, a background image (uploaded to `assets/`), and whether the
	// theme may be applied to the whole app (§6.7), which needs every pair at 4.5:1. It edits the theme file's JSON;
	// the code editor shows the same file.

	let {
		text,
		catalog,
		assets,
		onchange,
		onupload
	}: {
		/** The theme file's JSON. */
		text: string;
		catalog: Pick<HomeCatalog, 'tokens' | 'fonts'>;
		/** The pack's asset paths, for fonts and the background. */
		assets: string[];
		onchange: (text: string) => void;
		/** Adds a file to the pack's `assets/`; returns its path. */
		onupload: (file: File) => Promise<string>;
	} = $props();

	type Theme = {
		title?: string;
		description?: string;
		scheme?: 'light' | 'dark' | 'both';
		tokens?: Record<string, unknown>;
		background?: Record<string, unknown>;
		css?: string;
		appWide?: boolean;
	};

	const theme = $derived.by((): Theme | null => {
		try {
			const value = JSON.parse(text) as unknown;
			return value && typeof value === 'object' && !Array.isArray(value) ? (value as Theme) : null;
		} catch {
			return null;
		}
	});

	const scheme = $derived(theme?.scheme ?? 'both');
	// With 'both', colors are set per scheme; this is the one being edited.
	let editing = $state<Scheme>('light');
	const schemeOfColors = $derived<Scheme>(
		scheme === 'both' ? editing : scheme === 'dark' ? 'dark' : 'light'
	);

	const colorTokens = $derived(catalog.tokens.filter((token) => token.kind === 'color'));
	const fontTokens = $derived(catalog.tokens.filter((token) => token.kind === 'font'));
	const otherTokens = $derived(
		catalog.tokens.filter((token) => token.kind !== 'color' && token.kind !== 'font')
	);
	const fontAssets = $derived(assets.filter((path) => path.endsWith('.woff2')));
	const imageAssets = $derived(
		assets.filter((path) => /\.(png|jpe?g|webp|gif|avif|svg)$/.test(path))
	);

	const contrast = $derived(theme ? themeContrast(theme) : []);
	const failing = $derived(contrast.filter((pair) => !pair.passes));
	const values = $derived(theme ? tokensFor(theme.tokens ?? {}, schemeOfColors) : {});

	function write(change: (theme: Theme) => Theme) {
		if (!theme) return;
		onchange(JSON.stringify(change(structuredClone($state.snapshot(theme))), null, 2) + '\n');
	}

	/** The token map a color of the edited scheme goes into. */
	function colorMap(next: Theme): Record<string, unknown> {
		next.tokens ??= {};
		if (scheme !== 'both') return next.tokens;
		const own = next.tokens[schemeOfColors];
		if (own && typeof own === 'object') return own as Record<string, unknown>;
		const created: Record<string, unknown> = {};
		next.tokens[schemeOfColors] = created;
		return created;
	}

	function ownValue(name: string, color: boolean): string | undefined {
		const tokens = theme?.tokens ?? {};
		if (color && scheme === 'both') {
			const own = tokens[schemeOfColors] as Record<string, unknown> | undefined;
			const value = own?.[name] ?? tokens[name];
			return typeof value === 'string' ? value : undefined;
		}
		const value = tokens[name];
		return typeof value === 'string' ? value : undefined;
	}

	function setToken(name: string, value: string, color: boolean) {
		write((next) => {
			const map = color ? colorMap(next) : (next.tokens ??= {});
			if (value.trim()) map[name] = value.trim();
			else delete map[name];
			// A shared value would win over nothing per scheme: drop it when the scheme sets its own.
			if (color && scheme === 'both' && map !== next.tokens) delete next.tokens![name];
			return next;
		});
	}

	/** The app's own value of a token the theme leaves out (the picker starts from it). */
	const appValue = (name: string) =>
		getComputedStyle(document.documentElement).getPropertyValue(`--${name}`).trim();

	const hex = (rgb: [number, number, number] | null) =>
		rgb ? `#${rgb.map((c) => c.toString(16).padStart(2, '0')).join('')}` : '#000000';

	/** The color a token's picker shows: the theme's value, else the checked default, else the app's own. */
	function pickerColor(name: string, own: string | undefined): string {
		const value = own ?? values[name];
		const resolved = value === undefined ? null : resolveVars(value, values);
		return hex((resolved ? toRgb(resolved) : null) ?? toRgb(appValue(name)));
	}

	function setBackground(key: string, value: unknown) {
		write((next) => {
			const background = { ...(next.background ?? {}) };
			if (value === '' || value === undefined || value === false) delete background[key];
			else background[key] = value;
			if (Object.keys(background).length) next.background = background;
			else delete next.background;
			return next;
		});
	}

	let uploading = $state(false);
	async function upload(
		event: Event & { currentTarget: HTMLInputElement },
		use: (path: string) => void
	) {
		const file = event.currentTarget.files?.[0];
		event.currentTarget.value = '';
		if (!file) return;
		uploading = true;
		try {
			use(await onupload(file));
		} finally {
			uploading = false;
		}
	}

	const selectClass = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';
	const pairLabel = (fg: string, bg: string) => `${fg} / ${bg}`;
</script>

{#if !theme}
	<p class="p-4 text-sm text-destructive" role="alert" data-testid="home-theme-invalid">
		{t('homeEditor.theme.invalid')}
	</p>
{:else}
	<div class="flex flex-col gap-5 p-4" data-testid="home-theme-editor">
		<section class="grid gap-3 sm:grid-cols-2">
			<div class="flex flex-col gap-1.5">
				<Label for="theme-title">{t('homeEditor.theme.name')}</Label>
				<Input
					id="theme-title"
					value={theme.title ?? ''}
					maxlength={100}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
						write((next) => ({ ...next, title: e.currentTarget.value }))}
				/>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="theme-scheme">{t('homeEditor.theme.scheme')}</Label>
				<select
					id="theme-scheme"
					class={selectClass}
					value={scheme}
					onchange={(e: Event & { currentTarget: HTMLSelectElement }) =>
						write((next) => ({ ...next, scheme: e.currentTarget.value as Theme['scheme'] }))}
				>
					<option value="both">{t('homeEditor.theme.scheme.both')}</option>
					<option value="light">{t('homeEditor.theme.scheme.light')}</option>
					<option value="dark">{t('homeEditor.theme.scheme.dark')}</option>
				</select>
			</div>
		</section>

		<section class="flex flex-col gap-2" aria-labelledby="theme-contrast">
			<h3 id="theme-contrast" class="text-sm font-semibold">{t('homeEditor.theme.contrast')}</h3>
			<ul class="flex flex-wrap gap-2" data-testid="home-theme-contrast">
				{#each contrast as pair (`${pair.scheme}:${pair.foreground}`)}
					<li
						class={cn(
							'rounded-md border px-2 py-1 text-xs',
							pair.passes
								? 'border-[var(--status-ok)]/50'
								: 'border-destructive bg-destructive/10 text-destructive'
						)}
						data-pass={pair.passes}
					>
						{#if scheme === 'both'}<span class="text-muted-foreground">{pair.scheme} · </span>{/if}
						{pairLabel(pair.foreground, pair.background)}:
						<strong>{pair.ratio === null ? '?' : `${pair.ratio.toFixed(2)}:1`}</strong>
						<span class="sr-only">
							{pair.passes ? t('homeEditor.theme.passes') : t('homeEditor.theme.fails')}
						</span>
					</li>
				{/each}
			</ul>
			<label class="flex items-center gap-2 text-sm">
				<input
					type="checkbox"
					checked={theme.appWide === true && failing.length === 0}
					disabled={failing.length > 0}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
						write((next) => {
							if (e.currentTarget.checked) next.appWide = true;
							else delete next.appWide;
							return next;
						})}
					data-testid="home-theme-app-wide"
				/>
				{t('homeEditor.theme.appWide')}
			</label>
			{#if failing.length}
				<p class="text-xs text-muted-foreground" data-testid="home-theme-app-wide-reason">
					{t('homeEditor.theme.appWideBlocked', {
						minimum: minimumContrast,
						pairs: failing.map((p) => pairLabel(p.foreground, p.background)).join(', ')
					})}
				</p>
			{/if}
		</section>

		<section class="flex flex-col gap-2" aria-labelledby="theme-colors">
			<div class="flex flex-wrap items-center justify-between gap-2">
				<h3 id="theme-colors" class="text-sm font-semibold">{t('homeEditor.theme.colors')}</h3>
				{#if scheme === 'both'}
					<div class="flex gap-1" role="group" aria-label={t('homeEditor.theme.scheme')}>
						{#each ['light', 'dark'] as const as value (value)}
							<Button
								size="sm"
								variant={editing === value ? 'secondary' : 'ghost'}
								aria-pressed={editing === value}
								onclick={() => (editing = value)}
							>
								{t(`homeEditor.theme.scheme.${value}`)}
							</Button>
						{/each}
					</div>
				{/if}
			</div>
			<ul class="grid gap-2 sm:grid-cols-2">
				{#each colorTokens as token (token.name)}
					{@const own = ownValue(token.name, true)}
					{@const id = `token-${token.name}`}
					<li class="flex items-center gap-2" data-token={token.name}>
						<input
							type="color"
							class="size-8 shrink-0 cursor-pointer rounded border bg-transparent"
							aria-label={t('homeEditor.theme.pick', { name: token.name })}
							value={pickerColor(token.name, own)}
							oninput={(e) => setToken(token.name, e.currentTarget.value, true)}
						/>
						<div class="flex min-w-0 flex-1 flex-col">
							<label for={id} class="font-mono text-xs">{token.name}</label>
							<Input
								{id}
								class="h-8 font-mono text-xs"
								placeholder={t('homeEditor.theme.default')}
								value={own ?? ''}
								onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
									setToken(token.name, e.currentTarget.value, true)}
							/>
						</div>
						{#if own !== undefined}
							<Button
								size="icon"
								variant="ghost"
								class="size-7"
								aria-label={t('homeEditor.theme.reset', { name: token.name })}
								onclick={() => setToken(token.name, '', true)}
							>
								<RotateCcw />
							</Button>
						{/if}
					</li>
				{/each}
			</ul>
		</section>

		<section class="grid gap-3 sm:grid-cols-3" aria-labelledby="theme-fonts">
			<h3 id="theme-fonts" class="text-sm font-semibold sm:col-span-3">
				{t('homeEditor.theme.fonts')}
			</h3>
			{#each fontTokens as token (token.name)}
				{@const id = `token-${token.name}`}
				<div class="flex flex-col gap-1.5">
					<Label for={id} class="font-mono text-xs">{token.name}</Label>
					<select
						{id}
						class={selectClass}
						value={ownValue(token.name, false) ?? ''}
						onchange={(e: Event & { currentTarget: HTMLSelectElement }) =>
							setToken(token.name, e.currentTarget.value, false)}
					>
						<option value="">{t('homeEditor.theme.default')}</option>
						{#each catalog.fonts as font (font)}
							<option value={font}>{font}</option>
						{/each}
						{#each fontAssets as path (path)}
							<option value={`asset:${path}`}>{path}</option>
						{/each}
					</select>
				</div>
			{/each}
			<label class="flex items-center gap-2 text-sm sm:col-span-3">
				<Upload class="size-4" aria-hidden="true" />
				<span>{t('homeEditor.theme.uploadFont')}</span>
				<input
					type="file"
					accept=".woff2,font/woff2"
					class="text-xs"
					disabled={uploading}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) => upload(e, () => {})}
				/>
			</label>
			{#each otherTokens as token (token.name)}
				{@const id = `token-${token.name}`}
				<div class="flex flex-col gap-1.5">
					<Label for={id} class="font-mono text-xs">{token.name}</Label>
					<Input
						{id}
						class="h-9 font-mono text-xs"
						placeholder={t('homeEditor.theme.default')}
						value={ownValue(token.name, false) ?? ''}
						onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
							setToken(token.name, e.currentTarget.value, false)}
					/>
				</div>
			{/each}
		</section>

		<section class="grid gap-3 sm:grid-cols-2" aria-labelledby="theme-background">
			<h3 id="theme-background" class="text-sm font-semibold sm:col-span-2">
				{t('homeEditor.theme.background')}
			</h3>
			<div class="flex flex-col gap-1.5">
				<Label for="theme-bg-image">{t('homeEditor.theme.image')}</Label>
				<select
					id="theme-bg-image"
					class={selectClass}
					value={(theme.background?.image as string | undefined) ?? ''}
					onchange={(e: Event & { currentTarget: HTMLSelectElement }) =>
						setBackground('image', e.currentTarget.value)}
				>
					<option value="">{t('homeEditor.theme.none')}</option>
					{#each imageAssets as path (path)}
						<option value={`asset:${path}`}>{path}</option>
					{/each}
				</select>
				<input
					type="file"
					accept="image/png,image/jpeg,image/webp,image/gif,image/avif,image/svg+xml"
					class="text-xs"
					aria-label={t('homeEditor.theme.uploadImage')}
					disabled={uploading}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
						upload(e, (path) => setBackground('image', `asset:${path}`))}
				/>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="theme-bg-size">{t('homeEditor.theme.size')}</Label>
				<select
					id="theme-bg-size"
					class={selectClass}
					value={(theme.background?.size as string | undefined) ?? ''}
					onchange={(e: Event & { currentTarget: HTMLSelectElement }) =>
						setBackground('size', e.currentTarget.value)}
				>
					<option value="">{t('homeEditor.theme.default')}</option>
					<option value="cover">cover</option>
					<option value="contain">contain</option>
					<option value="auto">auto</option>
				</select>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="theme-bg-position">{t('homeEditor.theme.position')}</Label>
				<Input
					id="theme-bg-position"
					maxlength={40}
					value={(theme.background?.position as string | undefined) ?? ''}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
						setBackground('position', e.currentTarget.value.trim())}
				/>
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="theme-bg-overlay">{t('homeEditor.theme.overlay')}</Label>
				<Input
					id="theme-bg-overlay"
					class="font-mono text-xs"
					value={(theme.background?.overlay as string | undefined) ?? ''}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
						setBackground('overlay', e.currentTarget.value.trim())}
				/>
			</div>
			<label class="flex items-center gap-2 text-sm">
				<input
					type="checkbox"
					checked={theme.background?.repeat === true}
					onchange={(e: Event & { currentTarget: HTMLInputElement }) =>
						setBackground('repeat', e.currentTarget.checked)}
				/>
				{t('homeEditor.theme.repeat')}
			</label>
		</section>
	</div>
{/if}

<script lang="ts">
	import { CircleAlert, CircleCheck, RefreshCw } from '@lucide/svelte';
	import { getEngine, type SandboxEngine } from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The sandbox engine's state and what to do about it (spec 09 §7, spec 19 §6.4). Shared by onboarding step 2 and
	// Settings → Sandbox engine, so both say the same thing. `status` is `features.sandbox` until the engine has
	// been asked; "Check again" asks the server to look for the engine now.

	let {
		status: initial,
		details = false,
		onchecked
	}: {
		/** `features.sandbox` from `/api/meta`. */
		status: string;
		/** Show provider, version and endpoint. */
		details?: boolean;
		/** After "Check again" (the caller reloads `/api/meta`). */
		onchecked?: (engine: SandboxEngine) => void | Promise<void>;
	} = $props();

	let engine = $state<SandboxEngine | null>(null);
	let checking = $state(false);
	let error = $state('');
	const status = $derived(engine?.status ?? initial);

	export async function check() {
		checking = true;
		error = '';
		try {
			engine = await getEngine();
			await onchecked?.(engine);
		} catch (e) {
			error = e instanceof ApiError ? e.title : String(e);
		} finally {
			checking = false;
		}
	}

	$effect(() => {
		if (details && !engine) void check();
	});
</script>

<div class="flex flex-col gap-3">
	<div
		class="flex items-start gap-3 rounded-md border p-3"
		data-testid="sandbox-status"
		data-status={status}
	>
		{#if status === 'available'}
			<CircleCheck class="mt-0.5 size-5 shrink-0 text-status-ok" />
			<p class="text-sm">{t('onboarding.sandbox.available')}</p>
		{:else}
			<CircleAlert class="mt-0.5 size-5 shrink-0 text-status-waiting" />
			<div class="flex flex-col gap-1 text-sm">
				<p class="font-medium">
					{status === 'disabled'
						? t('onboarding.sandbox.disabled')
						: t('onboarding.sandbox.missing')}
				</p>
				<p class="text-muted-foreground">
					{status === 'disabled'
						? t('onboarding.sandbox.disabledHelp')
						: t('onboarding.sandbox.missingHelp')}
				</p>
				<p class="text-muted-foreground">{t('onboarding.sandbox.without')}</p>
			</div>
		{/if}
	</div>
	{#if details && engine}
		<dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-sm" data-testid="engine-details">
			<dt class="text-muted-foreground">{t('sandbox.engine.provider')}</dt>
			<dd>{engine.provider}</dd>
			<dt class="text-muted-foreground">{t('sandbox.engine.version')}</dt>
			<dd>{engine.version ?? '–'}</dd>
			<dt class="text-muted-foreground">{t('sandbox.engine.endpoint')}</dt>
			<dd class="font-mono text-xs break-all">{engine.endpoint ?? '–'}</dd>
			{#if engine.error}
				<dt class="text-muted-foreground">{t('sandbox.engine.error')}</dt>
				<dd class="text-xs break-all text-destructive">{engine.error}</dd>
			{/if}
		</dl>
	{/if}
	{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
	<div>
		<Button variant="outline" onclick={check} disabled={checking}>
			<RefreshCw class={cn(checking && 'animate-spin')} />{t('onboarding.sandbox.check')}
		</Button>
	</div>
</div>

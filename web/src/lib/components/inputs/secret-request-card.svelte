<script lang="ts">
	import { Check, CircleSlash, Clock, Eye, EyeOff, KeyRound } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		cancelInputRequest,
		getInputRequest,
		type InputRequest,
		type SecretPayload,
		type SecretResponse
	} from '#lib/api/inputs.ts';
	import {
		forgetSessionSecret,
		minRedactableLength,
		provideSecret
	} from '#lib/api/session-secrets.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { formatTime } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';

	/**
	 * A request for a session secret (spec 30 §7). The value lives only in this card's field until it is sent; it is never
	 * stored (no draft) and is cleared after submitting. Answered cards collapse to one line.
	 */
	let {
		id,
		payload,
		resolution = null,
		agentName = null,
		agentId = null,
		threadId = null,
		onresolved
	}: {
		id: string;
		payload: SecretPayload;
		resolution?: { response: unknown; answeredBy: 'User' | 'Timeout' | 'Cancelled' } | null;
		agentName?: string | null;
		/** The request's agent and thread: needed for "Forget" on an answered card. */
		agentId?: string | null;
		threadId?: string | null;
		onresolved?: (request: InputRequest) => void;
	} = $props();

	const keepOptions = [60, 480, 1440];

	let value = $state('');
	let visible = $state(false);
	let busy = $state(false);
	let submitted = $state<'provided' | 'declined' | null>(null);
	let forgotten = $state(false);
	// Spec 32 §6.7: also store the value as one of the agent's secret variables.
	let keep = $state(false);
	let keptFor = $state<string | null>(null);
	let notKept = $state(false);
	// The agent's lifetime, unless the user picks another one.
	let chosenTtl = $state<number | null>(null);
	const ttl = $derived(chosenTtl ?? payload.ttlMinutes);
	const ttlOptions = $derived(
		keepOptions.includes(payload.ttlMinutes) ? keepOptions : [...keepOptions, payload.ttlMinutes]
	);

	const pending = $derived(!resolution && !submitted);
	const response = $derived((resolution?.response ?? null) as SecretResponse | null);
	const provided = $derived(
		submitted === 'provided' || (resolution?.answeredBy === 'User' && response?.provided === true)
	);
	const keptForAgent = $derived(response?.keptForAgent ?? keptFor);
	const keepFailed = $derived(response?.notKept === true || notKept);
	const short = $derived(value.length > 0 && value.length < minRedactableLength);

	function keepLabel(minutes: number): string {
		return minutes % 60 === 0
			? t('input.secret.keepHours', { hours: minutes / 60 })
			: t('input.secret.keepMinutes', { minutes });
	}

	async function act(action: () => Promise<void>, outcome: 'provided' | 'declined') {
		busy = true;
		try {
			await action();
			submitted = outcome;
			value = '';
			visible = false;
			onresolved?.(await getInputRequest(id));
		} catch (error) {
			if (error instanceof ApiError && error.errorCode === 'agent_config_changed') {
				// Provided for this conversation, but the agent's settings couldn't take it.
				submitted = outcome;
				notKept = true;
				value = '';
				visible = false;
				toast.warning(error.detail ?? t('input.secret.notKept'));
				onresolved?.(await getInputRequest(id));
			} else if (error instanceof ApiError && error.errorCode === 'not_pending') {
				submitted = outcome;
				value = '';
				toast.info(t('input.error.notPending'));
			} else {
				toast.error(
					error instanceof ApiError ? (error.detail ?? error.title) : t('input.error.failed')
				);
			}
		} finally {
			busy = false;
		}
	}

	function provide(event: SubmitEvent) {
		event.preventDefault();
		if (!value || busy) return;
		const secret = value;
		const keepIt = keep && !!payload.canKeepForAgent;
		void act(async () => {
			await provideSecret(id, secret, ttl, keepIt);
			if (keepIt) keptFor = agentName ?? '';
		}, 'provided');
	}

	function decline() {
		void act(async () => {
			await cancelInputRequest(id);
		}, 'declined');
	}

	async function forget() {
		if (!agentId || !threadId) return;
		busy = true;
		try {
			await forgetSessionSecret(threadId, agentId, payload.name);
			forgotten = true;
			toast.success(t('input.secret.forgotten', { name: payload.name }));
		} catch (error) {
			if (error instanceof ApiError && error.status === 404) {
				forgotten = true;
			} else {
				toast.error(error instanceof ApiError ? error.title : t('input.error.failed'));
			}
		} finally {
			busy = false;
		}
	}
</script>

{#if !pending}
	<div class="flex w-full items-center gap-2 px-3 py-2" data-testid="secret-summary">
		{#if provided}
			<Check class="size-4 shrink-0 text-status-running" />
		{:else if resolution?.answeredBy === 'Timeout'}
			<Clock class="size-4 shrink-0 text-muted-foreground" />
		{:else}
			<CircleSlash class="size-4 shrink-0 text-muted-foreground" />
		{/if}
		<span class="min-w-0 flex-1 truncate" data-testid="input-summary">
			{#if provided}
				{t('input.secret.provided', { name: payload.name })}
				{#if keptForAgent !== null && keptForAgent !== undefined}
					<span data-testid="secret-kept">
						· {keptForAgent
							? t('input.secret.keptFor', { agent: keptForAgent })
							: t('input.secret.kept')}
					</span>
				{:else if keepFailed}
					<span class="text-status-waiting" data-testid="secret-not-kept">
						· {t('input.secret.notKeptShort')}
					</span>
				{/if}
				{#if response?.expiresAt}
					<span class="text-muted-foreground">
						· {t('input.secret.expires', {
							time: formatTime(response.expiresAt, { timeStyle: 'short' })
						})}
					</span>
				{/if}
			{:else if resolution?.answeredBy === 'Timeout'}
				{t('input.secret.expired', { name: payload.name })}
			{:else}
				{t('input.secret.declined', { name: payload.name })}
			{/if}
		</span>
		{#if provided && agentId && threadId && !forgotten}
			<Button
				variant="ghost"
				size="sm"
				disabled={busy}
				onclick={forget}
				data-testid="secret-forget"
			>
				{t('input.secret.forget')}
			</Button>
		{:else if provided && forgotten}
			<span class="text-xs text-muted-foreground">{t('input.secret.forgottenShort')}</span>
		{/if}
	</div>
{:else}
	<form class="flex flex-col gap-3 p-3" onsubmit={provide} autocomplete="off">
		<div class="flex items-start gap-2">
			<KeyRound class="mt-0.5 size-4 shrink-0 text-status-waiting" />
			<div class="min-w-0 flex-1">
				<p class="font-medium">
					{agentName
						? t('input.secret.titleWithAgent', { agent: agentName })
						: t('input.secret.title')}
				</p>
				<code class="font-mono text-sm" data-testid="secret-name">{payload.name}</code>
				{#if payload.replaces}
					<p class="text-xs text-status-waiting" data-testid="secret-replaces">
						{t('input.secret.replaces', { name: payload.name })}
					</p>
				{/if}
				{#if payload.overridesAgentSecret}
					<p class="text-xs text-status-waiting" data-testid="secret-overrides-agent">
						{t('input.secret.overridesAgent', { name: payload.name })}
					</p>
				{/if}
			</div>
		</div>
		<div class="flex flex-col gap-1">
			<span class="text-xs font-medium text-muted-foreground">{t('input.secret.agentSays')}</span>
			<div class="rounded-md border-l-2 bg-muted/50 px-2 py-1">
				<Markdown source={payload.reason} class="text-sm" />
			</div>
		</div>
		<div class="flex flex-wrap items-center gap-1" data-testid="secret-hosts">
			{#if payload.allowedHosts.length}
				<span class="text-xs text-muted-foreground">{t('input.secret.hosts')}</span>
				{#each payload.allowedHosts as host (host)}
					<span class="rounded-full border px-2 py-0.5 font-mono text-xs">{host}</span>
				{/each}
			{:else}
				<span class="text-xs text-muted-foreground">{t('input.secret.sandboxOnly')}</span>
			{/if}
		</div>
		<div class="flex items-center gap-1">
			<input
				type={visible ? 'text' : 'password'}
				bind:value
				autocomplete="off"
				spellcheck="false"
				autocapitalize="off"
				data-1p-ignore
				data-lpignore="true"
				aria-label={t('input.secret.value', { name: payload.name })}
				placeholder={t('input.secret.placeholder')}
				class="h-9 min-w-0 flex-1 rounded-md border border-input bg-surface px-2 font-mono text-sm shadow-xs"
				data-testid="secret-value"
			/>
			<Button
				type="button"
				variant="ghost"
				size="icon"
				aria-label={visible ? t('input.secret.hide') : t('input.secret.show')}
				aria-pressed={visible}
				onclick={() => (visible = !visible)}
				data-testid="secret-toggle"
			>
				{#if visible}<EyeOff />{:else}<Eye />{/if}
			</Button>
		</div>
		{#if short}
			<p class="text-xs text-status-waiting" data-testid="secret-short">
				{t('input.secret.short', { length: minRedactableLength })}
			</p>
		{/if}
		<label class="flex items-center gap-2 text-xs text-muted-foreground">
			{t('input.secret.keepFor')}
			<select
				class="rounded-md border border-input bg-surface px-1 py-0.5 text-xs"
				value={ttl}
				onchange={(event) => (chosenTtl = Number(event.currentTarget.value))}
				data-testid="secret-ttl"
			>
				{#each ttlOptions as minutes (minutes)}
					<option value={minutes}>{keepLabel(minutes)}</option>
				{/each}
			</select>
		</label>
		{#if payload.canKeepForAgent}
			<label class="flex items-start gap-2 text-xs" data-testid="secret-keep">
				<input
					type="checkbox"
					class="mt-0.5 accent-primary"
					bind:checked={keep}
					data-testid="secret-keep-checkbox"
				/>
				<span class="flex flex-col">
					<span class="font-medium">{t('input.secret.keepForAgent')}</span>
					<span class="text-muted-foreground">
						{t('input.secret.keepForAgentHelp', { name: payload.name })}
					</span>
				</span>
			</label>
		{/if}
		<p class="text-xs text-muted-foreground">{t('input.secret.note')}</p>
		<div class="flex flex-wrap gap-2">
			<Button type="submit" size="sm" disabled={busy || !value} data-testid="secret-provide">
				<KeyRound />{t('input.secret.provide')}
			</Button>
			<Button
				type="button"
				variant="ghost"
				size="sm"
				disabled={busy}
				onclick={decline}
				data-testid="secret-decline"
			>
				{t('input.secret.decline')}
			</Button>
		</div>
	</form>
{/if}

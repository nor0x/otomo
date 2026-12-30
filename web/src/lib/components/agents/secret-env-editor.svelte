<script lang="ts">
	import { Plus, Trash2 } from '@lucide/svelte';
	import { untrack } from 'svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import IssueList from './issue-list.svelte';
	import { issuesFor, type ConfigIssue } from '#lib/api/agents.ts';
	import { listSecrets, secretQueryKeys, type SecretDto } from '#lib/api/secrets.ts';
	import SecretCreateDialog from '#lib/components/settings/secret-create-dialog.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Agent editor → Sandbox & browser → Secret environment variables (spec 32 §7): rows of NAME and a workspace secret,
	// saved as `sandbox.secretEnv` (name → secret ID). Only references: the values stay in the secret store.

	let {
		secretEnv = $bindable(),
		templateNames = [],
		errors = []
	}: {
		secretEnv: Record<string, string>;
		/** The names the agent's sandbox template sets, for the "overrides" note. */
		templateNames?: string[];
		errors?: ConfigIssue[];
	} = $props();

	const NEW = '__new__';
	const select =
		'h-9 min-w-0 flex-1 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';
	const secrets = createQuery(() => ({ queryKey: secretQueryKeys.all, queryFn: listSecrets }));

	interface Row {
		key: number;
		name: string;
		secretId: string;
	}
	let nextKey = 0;
	// Rows keep their order and half-filled entries while typing; the bound map is rebuilt from the complete ones.
	let rows = $state<Row[]>(
		Object.entries(secretEnv ?? {}).map(([name, secretId]) => ({ key: nextKey++, name, secretId }))
	);
	let creatingFor = $state<Row | null>(null);

	function complete(list: Row[]): Record<string, string> {
		const map: Record<string, string> = {};
		for (const row of list) {
			const name = row.name.trim();
			if (name && row.secretId && !(name in map)) map[name] = row.secretId;
		}
		return map;
	}

	function sync() {
		secretEnv = complete(rows);
	}

	const same = (a: Record<string, string>, b: Record<string, string>) =>
		Object.keys(a).length === Object.keys(b).length &&
		Object.entries(a).every(([k, v]) => b[k] === v);

	// A map changed from outside (discard, a reloaded version) replaces the rows; our own edits match already.
	$effect(() => {
		const outside = secretEnv ?? {};
		const current = untrack(() => complete(rows));
		if (!same(outside, current)) {
			rows = Object.entries(outside).map(([name, secretId]) => ({
				key: nextKey++,
				name,
				secretId
			}));
		}
	});

	function add() {
		rows.push({ key: nextKey++, name: '', secretId: '' });
	}

	function remove(row: Row) {
		rows = rows.filter((r) => r.key !== row.key);
		sync();
	}

	function setName(row: Row, value: string) {
		// Environment variable names are upper case by convention; the server checks the pattern.
		row.name = value.toUpperCase();
		sync();
	}

	function pick(row: Row, value: string) {
		if (value === NEW) {
			creatingFor = row;
			return;
		}
		row.secretId = value;
		sync();
	}

	const known = $derived(new Set((secrets.data ?? []).map((s) => s.id)));
	const missing = (row: Row) => !!row.secretId && secrets.isSuccess && !known.has(row.secretId);
	const overrides = (row: Row) => !!row.name.trim() && templateNames.includes(row.name.trim());
</script>

<div class="flex flex-col gap-2" data-testid="secret-env">
	<div class="flex flex-col gap-0.5">
		<span class="text-sm font-medium">{t('agents.secretEnv.title')}</span>
		<span class="text-xs text-muted-foreground">{t('agents.secretEnv.help')}</span>
	</div>
	{#if rows.length}
		<ul class="flex flex-col gap-2">
			{#each rows as row (row.key)}
				<li class="flex flex-col gap-1" data-testid="secret-env-row">
					<div class="flex items-center gap-2">
						<Input
							class="w-56 font-mono"
							value={row.name}
							placeholder="GITHUB_TOKEN"
							maxlength={128}
							autocomplete="off"
							spellcheck={false}
							aria-label={t('agents.secretEnv.name')}
							oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
								setName(row, e.currentTarget.value)}
							data-testid="secret-env-name"
						/>
						<select
							class={select}
							value={row.secretId}
							aria-label={t('agents.secretEnv.secret')}
							onchange={(e) => {
								pick(row, e.currentTarget.value);
								if (e.currentTarget.value === NEW) e.currentTarget.value = row.secretId;
							}}
							data-testid="secret-env-secret"
						>
							<option value="" disabled>{t('agents.secretEnv.pick')}</option>
							{#if missing(row)}
								<option value={row.secretId}>{t('agents.secretEnv.missingOption')}</option>
							{/if}
							{#each secrets.data ?? [] as secret (secret.id)}
								<option value={secret.id}>
									{secret.hint ? `${secret.name} (••••${secret.hint})` : secret.name}
								</option>
							{/each}
							<option value={NEW}>{t('agents.secretEnv.newSecret')}</option>
						</select>
						<Button
							variant="ghost"
							size="icon"
							aria-label={t('agents.secretEnv.remove', { name: row.name || '…' })}
							onclick={() => remove(row)}
							data-testid="secret-env-remove"
						>
							<Trash2 />
						</Button>
					</div>
					{#if overrides(row)}
						<p class="text-xs text-muted-foreground" data-testid="secret-env-overrides">
							{t('agents.secretEnv.overridesTemplate', { name: row.name.trim() })}
						</p>
					{/if}
					{#if missing(row)}
						<p class="text-xs text-status-waiting" data-testid="secret-env-missing">
							{t('agents.secretEnv.missing')}
						</p>
					{/if}
					{#if row.name.trim()}
						<IssueList issues={issuesFor(errors, `sandbox.secretEnv.${row.name.trim()}`)} />
					{/if}
				</li>
			{/each}
		</ul>
	{/if}
	<IssueList issues={errors.filter((i) => i.field === 'sandbox.secretEnv')} />
	<div>
		<Button variant="outline" size="sm" onclick={add} data-testid="secret-env-add">
			<Plus />{t('agents.secretEnv.add')}
		</Button>
	</div>
</div>

<SecretCreateDialog
	bind:open={() => creatingFor !== null, (v) => !v && (creatingFor = null)}
	oncreated={(secret: SecretDto) => {
		const row = rows.find((r) => r.key === creatingFor?.key);
		if (row) {
			row.secretId = secret.id;
			sync();
		}
	}}
/>

import type { Schemas } from '#lib/api/client.ts';
import { t, type MessageKey } from '#lib/i18n/t.ts';

// Helpers for sharing packs (spec 26 §6.9): names for exports, and what an imported script block can see and do, in
// plain words.

type ImportBlock = Schemas['HomeImportBlockDto'];

/** A pack or item name from free text: lowercase letters, digits and '-', at most 40 characters. */
export function toName(text: string): string {
	return text
		.trim()
		.toLowerCase()
		.replace(/[^a-z0-9-]+/g, '-')
		.replace(/^-+|-+$/g, '')
		.slice(0, 40);
}

/** Whether a name is valid for a pack, an author or an item. */
export function isName(value: string): boolean {
	return /^[a-z0-9][a-z0-9-]{0,39}$/.test(value);
}

/** Whether `value` is a SemVer version such as 1.0.0 or 1.2.0-beta.1. */
export function isSemVer(value: string): boolean {
	return /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$/.test(
		value
	);
}

const scopeKeys: Record<string, MessageKey> = {
	user: 'settings.home.share.scope.user',
	workspace: 'settings.home.share.scope.workspace',
	now: 'settings.home.share.scope.now',
	agents: 'settings.home.share.scope.agents',
	inbox: 'settings.home.share.scope.inbox',
	threads: 'settings.home.share.scope.threads',
	delegations: 'settings.home.share.scope.delegations',
	jobs: 'settings.home.share.scope.jobs',
	artifacts: 'settings.home.share.scope.artifacts',
	knowledge: 'settings.home.share.scope.knowledge',
	prompts: 'settings.home.share.scope.prompts',
	usage: 'settings.home.share.scope.usage'
};

const intentKeys: Record<string, MessageKey> = {
	navigate: 'settings.home.share.intent.navigate',
	compose: 'settings.home.share.intent.compose',
	openUrl: 'settings.home.share.intent.openUrl',
	copy: 'settings.home.share.intent.copy',
	notify: 'settings.home.share.intent.notify'
};

/**
 * What a script block can see and ask for, as sentences: "Agent radar can see: your agents and their status,
 * delegations." and "It can ask to: open pages." Unknown names are shown as they are.
 */
export function blockAccess(block: ImportBlock): string[] {
	const lines: string[] = [];
	const sees = block.data.map((s) => (scopeKeys[s] ? t(scopeKeys[s]) : s));
	lines.push(
		sees.length
			? t('settings.home.share.canSee', { name: block.title, list: sees.join(', ') })
			: t('settings.home.share.seesNothing', { name: block.title })
	);
	const asks = block.intents.map((i) => (intentKeys[i] ? t(intentKeys[i]) : i));
	if (asks.length) lines.push(t('settings.home.share.canAsk', { list: asks.join(', ') }));
	if (block.storage) lines.push(t('settings.home.share.storage'));
	return lines;
}

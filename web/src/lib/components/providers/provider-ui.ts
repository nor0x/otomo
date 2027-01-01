import type { Component } from 'svelte';
import { Bot, FlaskConical, Plug, Route, Server, Sparkle, Wind } from '@lucide/svelte';
import type { ConnectionStatus, ModelCapability, ProviderKind } from '#lib/api/providers.ts';
import type { MessageKey } from '#lib/i18n/t.ts';

/** Generic icons per provider kind; no vendor logos (spec 04 §7). */
export const kindIcons: Record<ProviderKind, Component> = {
	OpenAI: Sparkle,
	Anthropic: Bot,
	OpenRouter: Route,
	OpenAICompatible: Plug,
	Ollama: Server,
	Fake: FlaskConical,
	Mistral: Wind
};

export function kindLabel(kind: ProviderKind): MessageKey {
	return `providers.kind.${kind}`;
}

export function statusLabel(status: ConnectionStatus): MessageKey {
	return `providers.status.${status}`;
}

export function capabilityLabel(capability: ModelCapability): MessageKey {
	return `models.capability.${capability}`;
}

export const statusColors: Record<ConnectionStatus, string> = {
	ok: 'bg-status-ok',
	error: 'bg-status-error',
	untested: 'bg-status-idle'
};

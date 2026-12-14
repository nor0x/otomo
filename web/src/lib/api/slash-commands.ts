import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';

// User-defined slash commands (spec 20 §5, §6.3).

export type SlashCommandDto = Schemas['SlashCommandDto'];
export type SlashCommandRequest = Schemas['SlashCommandRequest'];

export interface SlashCommandWithEtag {
	command: SlashCommandDto;
	etag: string;
}

export const slashCommandQueryKeys = {
	all: ['slash-commands'] as const,
	list: (agentId?: string) => ['slash-commands', 'list', agentId ?? null] as const
};

/** `slashCommands.updated`: a command was created, changed or deleted. */
export const slashCommandEvent = 'slashCommands.updated';

/** Names a user command cannot take (spec 19 §6.3). */
export const builtinCommandNames = [
	'new',
	'stop',
	'terminal',
	'files',
	'artifacts',
	'plan',
	'settings',
	'trace'
];

export const commandNamePattern = /^[a-z0-9-]{1,32}$/;

function withEtag(result: {
	data?: unknown;
	error?: unknown;
	response: Response;
}): SlashCommandWithEtag {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return {
		command: result.data as SlashCommandDto,
		etag: result.response.headers.get('ETag') ?? ''
	};
}

/** All commands, or those that show in one agent's chats (its own and the global ones). */
export function listSlashCommands(agentId?: string): Promise<SlashCommandDto[]> {
	return unwrap(api.GET('/api/slash-commands', { params: { query: { agentId } } }));
}

export async function getSlashCommand(id: string): Promise<SlashCommandWithEtag> {
	return withEtag(await api.GET('/api/slash-commands/{id}', { params: { path: { id } } }));
}

export async function createSlashCommand(body: SlashCommandRequest): Promise<SlashCommandWithEtag> {
	return withEtag(await api.POST('/api/slash-commands', { body }));
}

export async function updateSlashCommand(
	id: string,
	etag: string,
	body: SlashCommandRequest
): Promise<SlashCommandWithEtag> {
	return withEtag(
		await api.PUT('/api/slash-commands/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

export async function deleteSlashCommand(id: string, etag: string): Promise<void> {
	await unwrap(
		api.DELETE('/api/slash-commands/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag }
		})
	);
}

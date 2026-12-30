import { api, unwrap, type Schemas } from './client.ts';

// External CLI agents (spec 08): the CLI's status in the agent's sandbox, install, sign-in, the terms acknowledgment
// and the thread's terminal fallback.

export type ExternalCliStatus = Schemas['ExternalCliStatusDto'];
export type ExternalCliKind = NonNullable<Schemas['ExternalCliKind']>;
export type ExternalCliAuth = NonNullable<Schemas['ExternalCliAuth']>;
export type ExternalPermissionMode = NonNullable<Schemas['ExternalPermissionMode']>;
export type TerminalLaunch = Schemas['TerminalLaunchDto'];
export type CliProcessOutput = Schemas['CliProcessOutputDto'];
export type CliVersionSource = NonNullable<Schemas['CliVersionSource']>;

export const cliKinds: ExternalCliKind[] = ['ClaudeCode', 'Codex'];
/** A connected CLI account first: the default for new external agents (spec 28 §7). */
export const authModes: ExternalCliAuth[] = ['Account', 'Subscription', 'ApiKey'];
export const permissionModes: ExternalPermissionMode[] = ['AskOtomo', 'AcceptEdits', 'BypassAll'];

export const queryKeys = {
	status: (agentId: string) => ['external-cli', agentId] as const
};

export function getCliStatus(agentId: string): Promise<ExternalCliStatus> {
	return unwrap(api.GET('/api/agents/{id}/external-cli', { params: { path: { id: agentId } } }));
}

export function checkCli(agentId: string): Promise<ExternalCliStatus> {
	return unwrap(
		api.POST('/api/agents/{id}/external-cli/check', { params: { path: { id: agentId } } })
	);
}

export async function installCli(agentId: string): Promise<string> {
	const started = await unwrap(
		api.POST('/api/agents/{id}/external-cli/install', { params: { path: { id: agentId } } })
	);
	return started.processId;
}

export function installOutput(
	agentId: string,
	processId: string,
	offset: number
): Promise<CliProcessOutput> {
	return unwrap(
		api.GET('/api/agents/{id}/external-cli/install/{processId}', {
			params: { path: { id: agentId, processId }, query: { offset } }
		})
	);
}

export function signIn(agentId: string): Promise<TerminalLaunch> {
	return unwrap(
		api.POST('/api/agents/{id}/external-cli/sign-in', { params: { path: { id: agentId } } })
	);
}

export function acknowledgeTerms(agentId: string): Promise<ExternalCliStatus> {
	return unwrap(
		api.POST('/api/agents/{id}/external-cli/acknowledge-terms', {
			params: { path: { id: agentId } }
		})
	);
}

export function openThreadTerminal(threadId: string): Promise<TerminalLaunch> {
	return unwrap(
		api.POST('/api/threads/{id}/external-terminal', { params: { path: { id: threadId } } })
	);
}

/** What the status card says, in order of what the user has to do first. */
export type CliState = 'unchecked' | 'notInstalled' | 'notSignedIn' | 'ready';

export function cliState(status: ExternalCliStatus | undefined | null): CliState {
	if (!status?.checked) return 'unchecked';
	if (!status.installed) return 'notInstalled';
	if (!status.ready) return 'notSignedIn';
	return 'ready';
}

/** Whether a sign-in makes sense: subscription logins only (API keys need none). */
export function needsSignIn(status: ExternalCliStatus | undefined | null): boolean {
	return cliState(status) === 'notSignedIn' && status?.auth === 'Subscription';
}

/** The model badge of an external CLI agent: "<cli>:<model>" as in usage (spec 08 §9.1), the CLI's default when unset. */
export function externalModelLabel(config: {
	cli: ExternalCliKind;
	model?: string | null;
}): string {
	return `${config.cli === 'ClaudeCode' ? 'claude-code' : 'codex'}:${config.model ?? 'default'}`;
}

/**
 * What the status card says about the agent's CLI version (spec 28 §6.14), most urgent first: the pinned version is not
 * installed yet, or the running version is outside what otomo's adapter was tested with. Null when there is nothing to say.
 */
export function agentVersionNotice(
	status:
		| Pick<
				ExternalCliStatus,
				'checked' | 'installed' | 'pinnedVersion' | 'pinInstalled' | 'compatibility'
		  >
		| undefined
		| null
): 'pinNotInstalled' | 'olderThanSupported' | 'newerThanTested' | null {
	if (!status?.checked) return null;
	if (status.pinnedVersion && !status.pinInstalled) return 'pinNotInstalled';
	if (!status.installed) return null;
	if (status.compatibility === 'OlderThanSupported') return 'olderThanSupported';
	if (status.compatibility === 'NewerThanTested') return 'newerThanTested';
	return null;
}

import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';

// CLI accounts (spec 28): Claude Code and Codex signed in once in an account sandbox, mounted into agents' sandboxes,
// with their limit windows and usage.

export type CliAccount = Schemas['CliAccountDto'];
export type CliAccountAuth = Schemas['CliAccountAuth'];
export type CliAccountStatus = Schemas['CliAccountStatus'];
export type CliAccountRequest = Schemas['CliAccountRequest'];
export type CliAccountUpdate = Schemas['CliAccountUpdateRequest'];
export type LimitWindow = Schemas['LimitWindow'];
export type LimitState = Schemas['LimitState'];
export type UsagePeriods = Schemas['UsagePeriodsDto'];
export type UsageTotals = Schemas['UsageTotalsDto'];

export const accountAuthModes: CliAccountAuth[] = ['Subscription', 'ApiKey'];

export const queryKeys = {
	accounts: ['cli-accounts'] as const
};

/** Events on the workspace topic that change accounts (spec 28 §5.1). */
export const accountEvents = ['cliAccount.updated', 'cliAccount.deleted'] as const;

export function listAccounts(): Promise<CliAccount[]> {
	return unwrap(api.GET('/api/cli-accounts'));
}

/** The account and its ETag, for an update with If-Match. */
export async function getAccount(id: string): Promise<{ account: CliAccount; etag: string }> {
	const result = await api.GET('/api/cli-accounts/{id}', { params: { path: { id } } });
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { account: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

export function createAccount(body: CliAccountRequest): Promise<CliAccount> {
	return unwrap(api.POST('/api/cli-accounts', { body }));
}

export function updateAccount(
	id: string,
	etag: string,
	body: CliAccountUpdate
): Promise<CliAccount> {
	return unwrap(
		api.PUT('/api/cli-accounts/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

/** Reads the current ETag and applies the change (the card's menu edits one field at a time). */
export async function changeAccount(id: string, body: CliAccountUpdate): Promise<CliAccount> {
	const { etag } = await getAccount(id);
	return updateAccount(id, etag, body);
}

export function deleteAccount(id: string): Promise<unknown> {
	return unwrap(
		api.DELETE('/api/cli-accounts/{id}', {
			params: { path: { id }, query: { signOut: true } }
		})
	);
}

export async function installAccountCli(id: string, version?: string): Promise<string> {
	const started = await unwrap(
		api.POST('/api/cli-accounts/{id}/install', {
			params: { path: { id } },
			body: { version: version ?? null }
		})
	);
	return started.processId;
}

export function accountInstallOutput(id: string, processId: string, offset: number) {
	return unwrap(
		api.GET('/api/cli-accounts/{id}/install/{processId}', {
			params: { path: { id, processId }, query: { offset } }
		})
	);
}

/** Switches the account's CLI back to the version before the last update (spec 28 §6.12). */
export function rollbackAccountCli(id: string): Promise<CliAccount> {
	return unwrap(api.POST('/api/cli-accounts/{id}/rollback', { params: { path: { id } } }));
}

export function signInAccount(id: string): Promise<Schemas['TerminalLaunchDto']> {
	return unwrap(api.POST('/api/cli-accounts/{id}/sign-in', { params: { path: { id } } }));
}

export function signOutAccount(id: string): Promise<CliAccount> {
	return unwrap(api.POST('/api/cli-accounts/{id}/sign-out', { params: { path: { id } } }));
}

export function checkAccount(id: string, limits: boolean): Promise<CliAccount | undefined> {
	return unwrap(
		api.POST('/api/cli-accounts/{id}/check', { params: { path: { id } }, body: { limits } })
	);
}

// ── Presentation helpers ─────────────────────────────────────────────────────────────────────

/** What the card's status line says and which action it offers. */
export type AccountState = 'signedIn' | 'expiresSoon' | 'notSignedIn' | 'expired' | 'error';

const day = 24 * 60 * 60 * 1000;

export function accountState(account: CliAccount, now: number = Date.now()): AccountState {
	switch (account.status) {
		case 'Expired':
			return 'expired';
		case 'Error':
			return 'error';
		case 'NotSignedIn':
			return 'notSignedIn';
		default:
			if (account.credentialExpiresAt && Date.parse(account.credentialExpiresAt) - now < 14 * day)
				return 'expiresSoon';
			return 'signedIn';
	}
}

/** Whether the account needs (another) sign-in before runs can use it. */
export function needsSignIn(account: CliAccount): boolean {
	return account.auth === 'Subscription' && account.status !== 'SignedIn';
}

export function cliSlug(cli: CliAccount['cli']): 'claude-code' | 'codex' {
	return cli === 'Codex' ? 'codex' : 'claude-code';
}

export type CliCompatibility = Schemas['CliCompatibility'];
export type CliUpdatePolicy = Schemas['CliUpdatePolicy'];

/** The update policies in the order the dialog offers them (spec 28 §6.13). */
export const updatePolicies: CliUpdatePolicy[] = [
	'AutomaticTested',
	'Automatic',
	'Manual',
	'Pinned'
];

/** The vendor's release notes, linked from the card's version line. */
export function changelogUrl(cli: CliAccount['cli']): string {
	return cli === 'Codex'
		? 'https://github.com/openai/codex/releases'
		: 'https://github.com/anthropics/claude-code/blob/main/CHANGELOG.md';
}

/**
 * What the card says about the installed CLI version (spec 28 §6.12): a newer release, and whether otomo's adapter was
 * checked against the installed version. Null when there is nothing to say.
 */
export function versionNotice(
	account: Pick<CliAccount, 'auth' | 'updateAvailable' | 'compatibility'>
): 'updateAvailable' | 'newerThanTested' | 'olderThanSupported' | null {
	if (account.auth !== 'Subscription') return null;
	if (account.compatibility === 'OlderThanSupported') return 'olderThanSupported';
	if (account.updateAvailable) return 'updateAvailable';
	if (account.compatibility === 'NewerThanTested') return 'newerThanTested';
	return null;
}

/** The limit windows to show, the session window first, then weekly ones. */
export function windowsOf(account: Pick<CliAccount, 'limits'>): LimitWindow[] {
	const windows = account.limits?.windows ?? [];
	return [...windows].sort((a, b) => (a.durationMinutes ?? 0) - (b.durationMinutes ?? 0));
}

/** A window's used share for the bar, 0–100; a reached window without a number is full. */
export function usedPercent(window: LimitWindow): number {
	if (window.usedPercent === null || window.usedPercent === undefined) {
		return window.state === 'Reached' ? 100 : 0;
	}
	return Math.min(100, Math.max(0, window.usedPercent));
}

/** The bar's tone: the reported state, or the warning threshold when the CLI reports none. */
export function windowTone(window: LimitWindow, warnAtPercent = 90): 'ok' | 'warning' | 'reached' {
	if (window.state === 'Reached') return 'reached';
	if (window.state === 'Warning') return 'warning';
	if (warnAtPercent > 0 && usedPercent(window) >= warnAtPercent) return 'warning';
	return 'ok';
}

/** The window that limits the account most: reached first, then the highest use. */
export function tightestWindow(account: Pick<CliAccount, 'limits'>): LimitWindow | null {
	const windows = windowsOf(account);
	if (windows.length === 0) return null;
	return windows.reduce((worst, w) =>
		(w.state === 'Reached') !== (worst.state === 'Reached')
			? w.state === 'Reached'
				? w
				: worst
			: usedPercent(w) > usedPercent(worst)
				? w
				: worst
	);
}

/** The reached window of an account that is out of its limit, for the composer notice (spec 28 §6.8). */
export function reachedWindow(account: Pick<CliAccount, 'limits'>): LimitWindow | null {
	return windowsOf(account).find((w) => w.state === 'Reached') ?? null;
}

/** The account an agent's config uses: the named one, or the CLI's default. */
export function accountFor(
	accounts: readonly CliAccount[] | undefined,
	cli: CliAccount['cli'],
	accountId: string | null | undefined
): CliAccount | null {
	if (!accounts) return null;
	if (accountId) return accounts.find((a) => a.id === accountId) ?? null;
	return accounts.find((a) => a.cli === cli && a.isDefault) ?? null;
}

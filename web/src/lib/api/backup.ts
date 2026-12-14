import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';
import { saveBlob } from './sandboxes.ts';

// Backups (spec 20 §5, §6.4) and fresh authentication (D35). Restore is offline only: there is no endpoint for it.

export type BackupDto = Schemas['BackupDto'];
export type BackupSchedule = Schemas['BackupScheduleDto'];
export type BackupScheduleRequest = Schemas['BackupScheduleRequest'];

export const backupQueryKeys = {
	all: ['backups'] as const,
	list: ['backups', 'list'] as const,
	schedule: ['backups', 'schedule'] as const
};

/** `backups.updated`: a backup started, finished, failed or was deleted. */
export const backupEvent = 'backups.updated';

export const minPassphraseLength = 8;

export function listBackups(): Promise<BackupDto[]> {
	return unwrap(api.GET('/api/backup'));
}

export async function startBackup(passphrase: string | null): Promise<string> {
	const started = await unwrap(api.POST('/api/backup', { body: { passphrase } }));
	return started.backupId;
}

export async function deleteBackup(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/backup/{id}', { params: { path: { id } } }));
}

/** Saves the archive. Throws `ApiError` `reauthentication_required` unless {@link confirmPassword} ran in the last 10 minutes. */
export async function downloadBackup(backup: BackupDto): Promise<void> {
	const result = await api.GET('/api/backup/{id}/download', {
		params: { path: { id: backup.id } },
		parseAs: 'blob'
	});
	if (!result.response.ok || !(result.data instanceof Blob)) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	saveBlob(result.data, backup.fileName);
}

/** Fresh authentication (D35): the password again; sensitive actions are allowed for 10 minutes. */
export async function confirmPassword(password: string): Promise<string> {
	const confirmed = await unwrap(api.POST('/api/auth/confirm', { body: { password } }));
	return confirmed.freshUntil;
}

export async function getBackupSchedule(): Promise<{ schedule: BackupSchedule; etag: string }> {
	const result = await api.GET('/api/backup/schedule');
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { schedule: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

export async function saveBackupSchedule(
	etag: string,
	body: BackupScheduleRequest
): Promise<{ schedule: BackupSchedule; etag: string }> {
	const result = await api.PUT('/api/backup/schedule', { headers: { 'If-Match': etag }, body });
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { schedule: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

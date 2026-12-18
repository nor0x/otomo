import { formatDateTime } from '#lib/i18n/format.ts';
import { clock, presetOf, type Job, type JobRunStatus, type JobTrigger } from '#lib/api/jobs.ts';
import { t, type MessageKey } from '#lib/i18n/t.ts';

// Words for schedules and triggers (spec 16 §7: "Weekdays 08:00 Europe/Berlin").

export function weekdayName(day: number): string {
	return t(`jobs.cron.weekday.${day % 7}` as MessageKey);
}

/** "Daily at 08:00", "Weekdays at 08:00", "Every hour at :15", or the expression itself. */
export function describeCron(expression: string): string {
	const preset = presetOf(expression);
	switch (preset.kind) {
		case 'hourly':
			return t('jobs.cron.describe.hourly', { minute: String(preset.minute).padStart(2, '0') });
		case 'daily':
			return t('jobs.cron.describe.daily', { time: clock(preset.hour, preset.minute) });
		case 'weekdays':
			return t('jobs.cron.describe.weekdays', { time: clock(preset.hour, preset.minute) });
		case 'weekly':
			return t('jobs.cron.describe.weekly', {
				day: weekdayName(preset.day),
				time: clock(preset.hour, preset.minute)
			});
		case 'custom':
			return t('jobs.cron.describe.custom', { expression: preset.expression });
	}
}

export function describeTrigger(trigger: JobTrigger): string {
	switch (trigger.kind) {
		case 'Cron': {
			const zone = trigger.timeZone ?? t('jobs.cron.workspaceZone');
			return `${describeCron(trigger.cronExpression ?? '')} ${zone}`;
		}
		case 'Webhook':
			return t('jobs.trigger.webhook');
		case 'Manual':
			return t('jobs.trigger.manual');
	}
}

/** The enabled triggers in words, or "Manual only". */
export function describeTriggers(job: Job): string {
	const enabled = job.triggers.filter((tr) => tr.enabled);
	return enabled.length ? enabled.map(describeTrigger).join(' · ') : t('jobs.trigger.none');
}

export function runStatusLabel(status: JobRunStatus): string {
	return t(`jobs.runStatus.${status}` as MessageKey);
}

export function runStatusClass(status: JobRunStatus): string {
	switch (status) {
		case 'Succeeded':
			return 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300';
		case 'Failed':
			return 'bg-destructive/15 text-destructive';
		case 'Running':
		case 'Queued':
			return 'bg-primary/15 text-primary';
		default:
			return 'bg-muted text-muted-foreground';
	}
}

export function formatWhen(value: string | null | undefined): string {
	return value ? formatDateTime(value) : '–';
}

/** A time as seen in a zone ("Mon, Jan 4, 2027, 08:00"); the local time if the browser does not know the zone. */
export function formatInZone(value: string, timeZone: string): string {
	const options: Intl.DateTimeFormatOptions = {
		weekday: 'short',
		year: 'numeric',
		month: 'short',
		day: 'numeric',
		hour: '2-digit',
		minute: '2-digit'
	};
	try {
		return formatDateTime(value, { ...options, timeZone });
	} catch {
		return formatDateTime(value, options);
	}
}

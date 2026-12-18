import { t } from '#lib/i18n/t.ts';

/** The greeting of an empty chat (spec 23 §7.5): "Hi, I'm Ada." and the agent's description as its own sentence. */
export function greetingText(name: string, description: string | null | undefined): string {
	const hello = t('chat.greeting', { name });
	const about = (description ?? '').trim();
	if (!about) return hello;
	return `${hello} ${/[.!?…]$/.test(about) ? about : `${about}.`}`;
}

import { t } from '#lib/i18n/t.ts';

// Mentions in the composer (spec 23 §6.4, §7.6): the same parsing and addressing rules as the server's MentionParser and
// MentionAddressing, so the composer can show who will answer and which mentions will be ignored before sending. The
// server decides; this is a preview.

export interface ParsedMention {
	/** Lower case, without the `@`. */
	slug: string;
	/** The `@` and the slug as typed. */
	start: number;
	length: number;
}

export const minSlugLength = 2;
export const maxSlugLength = 64;
export const maxGuests = 5;

const isSlugChar = (c: string) => /^[A-Za-z0-9-]$/.test(c);
const isSpace = (c: string) => /^\s$/u.test(c);
const isPunctuation = (c: string) => /^\p{P}$/u.test(c);

function startsMention(text: string, at: number): boolean {
	if (at === 0) return true;
	const before = text[at - 1];
	return isSpace(before) || '([{"\''.includes(before);
}

function endsMention(text: string, end: number): boolean {
	if (end === text.length) return true;
	const after = text[end];
	return isSpace(after) || (isPunctuation(after) && after !== '_');
}

/** Every mention outside code, each slug once, in order. */
export function parseMentions(text: string): ParsedMention[] {
	if (!text.includes('@')) return [];
	const code = codeMask(text);
	const found: ParsedMention[] = [];
	const seen = new Set<string>();
	for (let i = 0; i < text.length; i++) {
		if (text[i] !== '@' || code[i] || !startsMention(text, i)) continue;
		let end = i + 1;
		while (end < text.length && isSlugChar(text[end])) end++;
		const length = end - i - 1;
		if (length >= minSlugLength && length <= maxSlugLength && endsMention(text, end)) {
			const slug = text.slice(i + 1, end).toLowerCase();
			if (!seen.has(slug)) {
				seen.add(slug);
				found.push({ slug, start: i, length: length + 1 });
			}
		}
		i = end - 1;
	}
	return found;
}

/** True for every character inside a fenced code block or a code span (CommonMark, simplified as on the server). */
function codeMask(text: string): boolean[] {
	const mask = new Array<boolean>(text.length).fill(false);
	let segmentStart = 0;
	let lineStart = 0;
	let fenceChar = '';
	let fenceLength = 0;
	let fenceStart = 0;
	while (lineStart < text.length) {
		const lineEnd = text.indexOf('\n', lineStart);
		const next = lineEnd < 0 ? text.length : lineEnd + 1;
		const fence = fenceOf(text, lineStart, lineEnd < 0 ? text.length : lineEnd);
		if (!fenceChar) {
			if (fence.length >= 3 && (fence.char === '~' || !fence.tail.includes('`'))) {
				maskSpans(text, segmentStart, lineStart, mask);
				fenceChar = fence.char;
				fenceLength = fence.length;
				fenceStart = lineStart;
			}
		} else if (fence.char === fenceChar && fence.length >= fenceLength && !fence.tail.trim()) {
			mask.fill(true, fenceStart, next);
			fenceChar = '';
			segmentStart = next;
		}
		lineStart = next;
	}
	if (fenceChar) mask.fill(true, fenceStart, text.length);
	else maskSpans(text, segmentStart, text.length, mask);
	return mask;
}

function fenceOf(
	text: string,
	start: number,
	end: number
): { char: string; length: number; tail: string } {
	let i = start;
	while (i < end && i - start < 3 && text[i] === ' ') i++;
	if (i >= end || (text[i] !== '`' && text[i] !== '~')) return { char: '', length: 0, tail: '' };
	const char = text[i];
	const runStart = i;
	while (i < end && text[i] === char) i++;
	return { char, length: i - runStart, tail: text.slice(i, end) };
}

function run(text: string, at: number, end: number): number {
	let j = at;
	while (j < end && text[j] === '`') j++;
	return j - at;
}

function maskSpans(text: string, start: number, end: number, mask: boolean[]): void {
	let i = start;
	while (i < end) {
		if (text[i] !== '`') {
			i++;
			continue;
		}
		const open = run(text, i, end);
		let j = i + open;
		let closed = false;
		while (j < end) {
			if (text[j] !== '`') {
				j++;
				continue;
			}
			const close = run(text, j, end);
			if (close === open) {
				mask.fill(true, i, j + close);
				i = j + close;
				closed = true;
				break;
			}
			j += close;
		}
		if (!closed) i += open;
	}
}

export type IgnoreReason =
	'not_found' | 'archived' | 'disabled' | 'external_cli' | 'guest_busy' | 'too_many';

/** An agent the composer knows (from `GET /api/agents`). */
export interface MentionCandidate {
	id: string;
	slug: string;
	name: string;
	enabled: boolean;
	archivedAt: string | null;
	harnessKind: 'Native' | 'ExternalCli';
}

export interface IgnoredMentionView extends ParsedMention {
	reason: IgnoreReason;
}

export interface Addressing<T extends MentionCandidate> {
	guests: T[];
	ignored: IgnoredMentionView[];
	/** The host answers: no valid mention, or the host mentioned too. */
	hostAddressed: boolean;
	/** At least one mention is valid (the host's included). */
	mentions: boolean;
}

/** Why an agent cannot be mentioned here (the server's order of checks), or null. */
export function ignoreReason(
	agent: MentionCandidate,
	host: Pick<MentionCandidate, 'harnessKind'>,
	busy: ReadonlySet<string>
): IgnoreReason | null {
	if (agent.archivedAt) return 'archived';
	if (!agent.enabled) return 'disabled';
	if (host.harnessKind !== 'Native' || agent.harnessKind !== 'Native') return 'external_cli';
	if (busy.has(agent.id)) return 'guest_busy';
	return null;
}

/**
 * Who a message addresses (spec 23 §6.4): `host` is the thread's agent; `busy` the guests whose thread for this
 * conversation has an active run.
 */
export function addressMentions<T extends MentionCandidate>(
	text: string,
	agents: readonly T[],
	host: Pick<MentionCandidate, 'id' | 'harnessKind'>,
	busy: ReadonlySet<string> = new Set()
): Addressing<T> {
	const bySlug = new Map(agents.map((a) => [a.slug.toLowerCase(), a]));
	const guests: T[] = [];
	const ignored: IgnoredMentionView[] = [];
	let hostMentioned = false;
	for (const mention of parseMentions(text)) {
		const agent = bySlug.get(mention.slug);
		if (!agent) {
			ignored.push({ ...mention, reason: 'not_found' });
			continue;
		}
		if (agent.id === host.id) {
			hostMentioned = true;
			continue;
		}
		const reason =
			ignoreReason(agent, host, busy) ?? (guests.length >= maxGuests ? 'too_many' : null);
		if (reason) ignored.push({ ...mention, reason });
		else guests.push(agent);
	}
	const mentions = hostMentioned || guests.length > 0;
	return { guests, ignored, hostAddressed: !mentions || hostMentioned, mentions };
}

/**
 * The recipient line above the composer (spec 23 §7.6): "To: Researcher — Ada won't answer", or "To: Researcher, then
 * Ada" when the host is mentioned too. Null when no guest is addressed.
 */
export function recipientText(
	guests: readonly string[],
	host: string,
	hostAddressed: boolean
): string | null {
	if (!guests.length) return null;
	const list = guests.join(', ');
	return hostAddressed
		? t('chat.mention.recipients.then', { guests: list, host })
		: t('chat.mention.recipients.silent', { guests: list, host });
}

/** Why a mention is ignored, for the warning under the text. */
export function ignoredText(mention: Pick<IgnoredMentionView, 'slug' | 'reason'>): string {
	return t(`chat.mention.ignored.${mention.reason}`, { slug: mention.slug, max: maxGuests });
}

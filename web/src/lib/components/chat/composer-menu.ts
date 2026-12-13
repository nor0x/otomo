import type { Schemas } from '#lib/api/client.ts';
import type { MessageKey } from '#lib/i18n/t.ts';

// What the composer's popup menus offer (spec 19 §6.3): `/` commands at the start of the message,
// `@` agent mentions anywhere.

export type Trigger =
	| { kind: 'slash'; query: string; start: number; end: number }
	| { kind: 'mention'; query: string; start: number; end: number };

/** The menu to show for the text before the caret, if any. */
export function findTrigger(text: string, caret: number): Trigger | null {
	const before = text.slice(0, caret);
	const slash = /^\/([\w-]*)$/.exec(before);
	if (slash) return { kind: 'slash', query: slash[1].toLowerCase(), start: 0, end: caret };
	const mention = /(^|\s)@([\w-]*)$/.exec(before);
	if (mention)
		return {
			kind: 'mention',
			query: mention[2].toLowerCase(),
			start: caret - mention[2].length - 1,
			end: caret
		};
	return null;
}

/** `text` with `[start, end)` replaced, and the caret after the insertion. */
export function replaceRange(
	text: string,
	start: number,
	end: number,
	insert: string
): { text: string; caret: number } {
	return { text: text.slice(0, start) + insert + text.slice(end), caret: start + insert.length };
}

export type BuiltinCommand =
	'new' | 'stop' | 'terminal' | 'files' | 'artifacts' | 'plan' | 'settings' | 'trace';

export interface SlashCommand {
	name: BuiltinCommand;
	description: MessageKey;
	/** Milestone of the spec that builds it; the command shows a notice until then. */
	later?: string;
}

/** Built-in commands. User-defined commands (prompt templates) come with spec 20 (M7). */
export const builtinCommands: SlashCommand[] = [
	{ name: 'new', description: 'chat.command.new' },
	{ name: 'stop', description: 'chat.command.stop' },
	{ name: 'plan', description: 'chat.command.plan' },
	{ name: 'settings', description: 'chat.command.settings' },
	{ name: 'terminal', description: 'chat.command.terminal', later: 'M2' },
	{ name: 'files', description: 'chat.command.files', later: 'M2' },
	{ name: 'artifacts', description: 'chat.command.artifacts', later: 'M5' },
	{ name: 'trace', description: 'chat.command.trace', later: 'M7' }
];

export function matchCommands(query: string): SlashCommand[] {
	return builtinCommands.filter((c) => c.name.startsWith(query));
}

/** A message that is exactly one command (`/stop`), so Enter runs it instead of sending. */
export function exactCommand(text: string): SlashCommand | null {
	const match = /^\/([\w-]+)\s*$/.exec(text);
	return match ? (builtinCommands.find((c) => c.name === match[1].toLowerCase()) ?? null) : null;
}

export interface MentionAgent {
	id: string;
	name: string;
	slug: string;
}

/** An agent as the `@` picker shows it. */
export interface ComposerAgent extends MentionAgent {
	appearance: Schemas['AgentAppearance'];
}

/** Agents whose slug or name starts with the query (any word of the name), slug matches first. */
export function matchAgents<T extends MentionAgent>(agents: T[], query: string, limit = 8): T[] {
	const q = query.toLowerCase();
	const bySlug = agents.filter((a) => a.slug.toLowerCase().startsWith(q));
	const byName = agents.filter(
		(a) =>
			!bySlug.includes(a) &&
			a.name
				.toLowerCase()
				.split(/\s+/)
				.some((word) => word.startsWith(q))
	);
	return [...bySlug, ...byName].slice(0, limit);
}

export type MenuOption =
	| { kind: 'command'; key: string; command: SlashCommand }
	| { kind: 'agent'; key: string; agent: ComposerAgent };

/** The options of the menu `trigger` opens. */
export function menuOptions(trigger: Trigger | null, agents: ComposerAgent[]): MenuOption[] {
	if (!trigger) return [];
	return trigger.kind === 'slash'
		? matchCommands(trigger.query).map((command) => ({
				kind: 'command',
				key: command.name,
				command
			}))
		: matchAgents(agents, trigger.query).map((agent) => ({ kind: 'agent', key: agent.id, agent }));
}

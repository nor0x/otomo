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
}

/** Built-in commands; the user's own commands (prompt templates, spec 20) come from the server. */
export const builtinCommands: SlashCommand[] = [
	{ name: 'new', description: 'chat.command.new' },
	{ name: 'stop', description: 'chat.command.stop' },
	{ name: 'plan', description: 'chat.command.plan' },
	{ name: 'settings', description: 'chat.command.settings' },
	{ name: 'terminal', description: 'chat.command.terminal' },
	{ name: 'files', description: 'chat.command.files' },
	{ name: 'artifacts', description: 'chat.command.artifacts' },
	{ name: 'trace', description: 'chat.command.trace' }
];

export function matchCommands(query: string): SlashCommand[] {
	return builtinCommands.filter((c) => c.name.startsWith(query));
}

/** A user-defined command (spec 20 §6.3): its prompt template is sent with the text after the command. */
export interface UserCommand {
	id: string;
	name: string;
	description: string;
	promptTemplate: string;
}

export function matchUserCommands(commands: UserCommand[], query: string): UserCommand[] {
	return commands.filter((c) => c.name.startsWith(query));
}

/** The user command a message starts with (`/summarize the text…`), and the text after it. */
export function userCommandOf(
	text: string,
	commands: UserCommand[]
): { command: UserCommand; input: string } | null {
	const match = /^\/([a-z0-9-]+)(?:\s+([\s\S]*))?$/.exec(text.trim());
	if (!match) return null;
	const command = commands.find((c) => c.name === match[1]);
	return command ? { command, input: (match[2] ?? '').trim() } : null;
}

export interface TemplateValues {
	input: string;
	/** Today as YYYY-MM-DD. */
	date: string;
	agentName: string;
}

/**
 * Fills a command's template (spec 20 §6.3): `{{input}}`, `{{date}}` and `{{agent.name}}`; other `{{…}}` stay as they
 * are. Text after the command goes below a template that has no `{{input}}`, so nothing the user typed is lost.
 */
export function expandTemplate(template: string, values: TemplateValues): string {
	const known: Record<string, string> = {
		input: values.input,
		date: values.date,
		'agent.name': values.agentName
	};
	const expanded = template.replace(/\{\{\s*([\w.]+)\s*\}\}/g, (whole, name: string) =>
		name in known ? known[name] : whole
	);
	const usesInput = /\{\{\s*input\s*\}\}/.test(template);
	return (usesInput || !values.input ? expanded : `${expanded}\n\n${values.input}`).trim();
}

/** Today in the browser's time zone as YYYY-MM-DD. */
export function today(now = new Date()): string {
	const pad = (n: number) => String(n).padStart(2, '0');
	return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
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
	description?: string;
	status?: Schemas['AgentStatus'];
	enabled?: boolean;
	archivedAt?: string | null;
	harnessKind?: Schemas['HarnessKind'];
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
	| { kind: 'user'; key: string; command: UserCommand }
	| { kind: 'agent'; key: string; agent: ComposerAgent };

/** The options of the menu `trigger` opens: built-in commands first, then the user's own. */
export function menuOptions(
	trigger: Trigger | null,
	agents: ComposerAgent[],
	commands: UserCommand[] = []
): MenuOption[] {
	if (!trigger) return [];
	if (trigger.kind === 'mention')
		return matchAgents(agents, trigger.query).map((agent) => ({
			kind: 'agent',
			key: agent.id,
			agent
		}));
	return [
		...matchCommands(trigger.query).map((command): MenuOption => ({
			kind: 'command',
			key: command.name,
			command
		})),
		...matchUserCommands(commands, trigger.query).map((command): MenuOption => ({
			kind: 'user',
			key: `user:${command.id}`,
			command
		}))
	];
}

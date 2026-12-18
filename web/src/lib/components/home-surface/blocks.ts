import type { Component } from 'svelte';
import AgentAvatarBlock from './blocks/agent-avatar-block.svelte';
import AgentBlock from './blocks/agent-block.svelte';
import AgentsBlock from './blocks/agents-block.svelte';
import BoardBlock from './blocks/board-block.svelte';
import ClockBlock from './blocks/clock-block.svelte';
import ComposerBlock from './blocks/composer-block.svelte';
import DelegationsBlock from './blocks/delegations-block.svelte';
import GreetingBlock from './blocks/greeting-block.svelte';
import ImageBlock from './blocks/image-block.svelte';
import KnowledgeBaseBlock from './blocks/knowledge-base-block.svelte';
import LinkBlock from './blocks/link-block.svelte';
import PromptsBlock from './blocks/prompts-block.svelte';
import QuickPromptBlock from './blocks/quick-prompt-block.svelte';
import RoomBlock from './blocks/room-block.svelte';
import ScreenBlock from './blocks/screen-block.svelte';
import ThreadBlock from './blocks/thread-block.svelte';
import ThreadsBlock from './blocks/threads-block.svelte';
import Widgets from './blocks/widgets.svelte';

/** Props every built-in block gets: its validated options and its type. */
export interface BlockProps {
	options?: Record<string, unknown>;
	type: string;
}

/** The spec 20 widgets, rendered by one component that picks by type. */
export const widgetBlocks = [
	'inbox',
	'running-now',
	'upcoming-jobs',
	'job-status',
	'usage',
	'pinned-artifacts',
	'artifact',
	'markdown'
] as const;

/**
 * The built-in blocks of spec 26 §5.4 (the catalog's `blocks.json`). A type missing here shows the "not available"
 * frame instead of failing the design.
 */
export const builtInBlocks: Readonly<Record<string, Component<BlockProps>>> = {
	room: RoomBlock,
	// The board has no options.
	board: BoardBlock,
	agents: AgentsBlock,
	agent: AgentBlock,
	'agent-avatar': AgentAvatarBlock,
	greeting: GreetingBlock,
	composer: ComposerBlock,
	'quick-prompt': QuickPromptBlock,
	prompts: PromptsBlock,
	thread: ThreadBlock,
	threads: ThreadsBlock,
	screen: ScreenBlock,
	delegations: DelegationsBlock,
	'knowledge-base': KnowledgeBaseBlock,
	clock: ClockBlock,
	image: ImageBlock,
	link: LinkBlock,
	...Object.fromEntries(widgetBlocks.map((type) => [type, Widgets]))
};

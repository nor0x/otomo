import type { Component } from 'svelte';
import BoardBlock from './blocks/board-block.svelte';
import RoomBlock from './blocks/room-block.svelte';

/** Props every built-in block gets: its validated options. */
export interface BlockProps {
	options?: Record<string, unknown>;
}

/**
 * The built-in blocks this client renders (spec 26 §5.4). HD-06 adds the rest of the catalog; a type missing here
 * shows the "not available" frame instead of failing the design.
 */
export const builtInBlocks: Readonly<Record<string, Component<BlockProps>>> = {
	room: RoomBlock,
	// The board has no options.
	board: BoardBlock as Component<BlockProps>
};

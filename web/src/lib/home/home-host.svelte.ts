import { goto } from '$app/navigation';
import type { QueryClient } from '@tanstack/svelte-query';
import { toast } from 'svelte-sonner';
import type { ResolvedDesign } from '#lib/api/home.ts';
import type { InputRequest } from '#lib/api/inputs.ts';
import { t } from '#lib/i18n/t.ts';
import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';
import { setDesignContext, type ScriptBlockInfo } from './block-context.ts';
import { HomeDataClient, setHomeData, type HomeDataFetcher } from './data.svelte.ts';
import { setApprovalGuard } from './guard.ts';
import { setIntentHost } from './intents.ts';
import { RoomData, setRoomData } from './room-data.svelte.ts';

// What a home surface needs from its page (spec 26 §6.1, §6.6): room and home data, the design context of its blocks,
// the intents they may ask for, and the approval guard. The home page and the editor's live preview both call
// setupHomeHost while their component initializes; they render the approval and link dialogs from its state.

export interface HomeHostOptions {
	hub: RealtimeHub;
	queryClient: QueryClient;
	/** The design on screen (null for Room). */
	design: () => ResolvedDesign | null;
	/** Whether approvals go through the dialog outside the surface (a template, or a theme with CSS). */
	guarded: () => boolean;
	/** Where home data comes from (the editor's sample data); the server by default. */
	fetcher?: HomeDataFetcher;
}

export class HomeHost {
	readonly room: RoomData;
	readonly homeData: HomeDataClient;
	approval = $state<{ request: InputRequest; agentName: string } | null>(null);
	externalUrl = $state<string | null>(null);

	constructor(options: HomeHostOptions) {
		this.room = setRoomData(new RoomData(options.hub, options.queryClient));
		this.homeData = setHomeData(new HomeDataClient(options.hub, options.fetcher));
		const shown = options.design;
		setDesignContext({
			get ref() {
				return shown()?.ref;
			},
			get assets() {
				return shown()?.assets ?? {};
			},
			get scriptBlocks() {
				return (shown()?.scriptBlocks ?? {}) as Record<string, ScriptBlockInfo>;
			},
			get theme() {
				const theme = shown()?.theme;
				return theme
					? { scheme: theme.scheme, light: theme.light ?? {}, dark: theme.dark ?? {} }
					: null;
			}
		});

		// What blocks may ask for (§6.6): routes, a prefilled composer, and dialogs or toasts outside the surface.
		setIntentHost({
			agents: () => this.room.agents,
			goto: (path) => void goto(path),
			openUrl: (url) => (this.externalUrl = url),
			copy: (text) =>
				toast(t('home.intent.copyTitle'), {
					description: text.length > 120 ? `${text.slice(0, 120)}…` : text,
					action: {
						label: t('home.intent.copy'),
						onClick: () => void navigator.clipboard.writeText(text)
					}
				}),
			notify: (text) => toast(text)
		});

		setApprovalGuard({
			get guarded() {
				return options.guarded();
			},
			open: (request, agentName) => (this.approval = { request, agentName })
		});
	}

	dispose(): void {
		this.room.dispose();
		this.homeData.dispose();
	}
}

/** Sets up the home surface's contexts; call while a component initializes and dispose on destroy. */
export function setupHomeHost(options: HomeHostOptions): HomeHost {
	return new HomeHost(options);
}

import type { AppUpdateState, NativeBridge } from './bridge.ts';

type UpdateBridge = Pick<
	NativeBridge,
	'getAppUpdate' | 'checkForAppUpdate' | 'setAppUpdateAutomatic' | 'applyAppUpdate'
>;

/** How often the state is read while nothing moves, and while a check, download or restart runs (spec 24 §7). */
export const idlePollMs = 5 * 60 * 1000;
export const busyPollMs = 1000;

const busy = new Set<AppUpdateState['status']>(['checking', 'downloading', 'applying']);

/** Whether the state is one the SPA shows anything for: this copy can update itself. */
export function canUpdate(state: AppUpdateState | null): boolean {
	return state?.support === 'supported';
}

/**
 * The desktop app's update as the SPA sees it (spec 24 §7): reads `getAppUpdate` every 5 minutes, every second while a
 * check, download or restart runs, and once after each action. The Updates card and the shell banner share one.
 * Outside the desktop apps it reads once (`unavailable`) and stops.
 */
export class AppUpdateWatch {
	state = $state<AppUpdateState | null>(null);
	/** "Later" in the banner: hidden until the next app run. */
	dismissed = $state(false);
	/** The last action failed (its code, for the message). */
	error = $state<string | null>(null);

	#bridge: UpdateBridge;
	#timer: ReturnType<typeof setTimeout> | null = null;
	#users = 0;

	constructor(bridge: UpdateBridge) {
		this.#bridge = bridge;
	}

	/** Starts reading; returns the stop function. Several users share one schedule. */
	start(): () => void {
		this.#users++;
		if (this.#users === 1) void this.refresh();
		return () => {
			this.#users--;
			if (this.#users === 0) this.#clear();
		};
	}

	async refresh(): Promise<void> {
		this.#clear();
		try {
			this.state = await this.#bridge.getAppUpdate();
		} catch {
			// The bridge answers this read on every platform; a failure leaves the last state and tries again later.
		}
		this.#schedule();
	}

	async check(): Promise<void> {
		await this.#act(() => this.#bridge.checkForAppUpdate());
	}

	async setAutomatic(enabled: boolean): Promise<void> {
		await this.#act(() => this.#bridge.setAppUpdateAutomatic(enabled));
	}

	/** "Restart to update": the app quits once this resolves; the state shows `applying` until then. */
	async apply(): Promise<void> {
		if (this.state) this.state = { ...this.state, status: 'applying' };
		await this.#act(async () => {
			await this.#bridge.applyAppUpdate();
			return null;
		});
	}

	async #act(call: () => Promise<AppUpdateState | null>): Promise<void> {
		this.error = null;
		try {
			const next = await call();
			if (next) this.state = next;
		} catch (error) {
			this.error = (error as { code?: unknown } | null)?.code?.toString() ?? 'internal_error';
		}
		await this.refresh();
	}

	#schedule() {
		if (this.#users === 0 || !canUpdate(this.state)) return;
		const delay = this.state && busy.has(this.state.status) ? busyPollMs : idlePollMs;
		this.#timer = setTimeout(() => void this.refresh(), delay);
	}

	#clear() {
		if (this.#timer !== null) clearTimeout(this.#timer);
		this.#timer = null;
	}
}

let shared: AppUpdateWatch | null = null;

/** The app's one watch over the native bridge. */
export function appUpdateWatch(bridge: UpdateBridge): AppUpdateWatch {
	shared ??= new AppUpdateWatch(bridge);
	return shared;
}

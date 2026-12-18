// Types for the parts of avatomo 0.1.0 that otomo uses (spec 23 §5.3). avatomo.js itself is vendored unchanged.

export type AvatomoMood =
	| 'neutral'
	| 'happy'
	| 'sad'
	| 'surprised'
	| 'alert'
	| 'sleep'
	| 'thinking'
	| 'love'
	| 'focused'
	| 'grumpy';

export type AvatomoReaction =
	'jump' | 'bounce' | 'squish' | 'shake' | 'nod' | 'wiggle' | 'tilt' | 'shiver' | 'blink';

export type AvatomoState = 'idle' | 'follow' | 'stare' | 'alert' | 'sleep';

export type AvatomoGaze =
	'wander' | 'pointer' | 'viewer' | 'none' | Element | AvatomoAvatar | { x: number; y: number };

export interface AvatomoOptions {
	seed?: string;
	mood?: AvatomoMood;
	gaze?: AvatomoGaze;
	/** Hover blush and click = poke. avatomo's own default is true. */
	interactive?: boolean;
	/** Milliseconds of user inactivity before it dozes off (0 = never). */
	sleepAfter?: number;
	/** Pixels; the default fills the target element. */
	size?: number | null;
}

export interface AvatomoColors {
	base: string;
	light: string;
	dark: string;
	shade: string;
	ink: string;
	cheek: string;
	accent: string;
	accentLight: string;
	accentDark: string;
	alert: string;
	heart: string;
	hair: string;
	hairLight: string;
	hairDark: string;
}

export interface AvatomoTraits {
	seed: string;
	version: string;
	hue: number;
	colors: AvatomoColors;
	accessory: string;
	hair: string;
}

export interface AvatomoAvatar {
	readonly el: Element;
	readonly svg: SVGSVGElement;
	readonly seed: string;
	readonly mood: AvatomoMood;
	readonly gaze: AvatomoGaze;
	readonly state: AvatomoState | null;
	readonly asleep: boolean;
	setSeed(seed: string): this;
	setMood(mood: AvatomoMood): this;
	setGaze(gaze: AvatomoGaze): this;
	set(options: AvatomoOptions): this;
	setState(name: AvatomoState | AvatomoMood | AvatomoReaction, target?: AvatomoGaze): this;
	react(name: AvatomoReaction, amp?: number): this;
	emote(mood: AvatomoMood, ms?: number): this;
	talk(arg?: boolean | number): this;
	say(text: string): this;
	poke(): this;
	on(
		event: 'poke' | 'mood' | 'react' | 'state' | 'sleep' | 'wake',
		fn: (data: unknown) => void
	): this;
	off(event: string, fn?: (data: unknown) => void): this;
	toSVG(options?: { mood?: AvatomoMood; size?: number }): string;
	destroy(): void;
}

export interface AvatomoStaticOptions {
	mood?: AvatomoMood;
	size?: number;
	lookX?: number;
	lookY?: number;
	time?: number;
}

export interface Avatomo {
	readonly version: string;
	create(target: Element | string, options?: AvatomoOptions): AvatomoAvatar;
	Avatar: new (target: Element | string, options?: AvatomoOptions) => AvatomoAvatar;
	traits(seed: string): AvatomoTraits;
	toSVG(seed: string, options?: AvatomoStaticOptions): string;
	toDataURI(seed: string, options?: AvatomoStaticOptions): string;
	defineElement(name?: string): void;
	readonly moods: AvatomoMood[];
	readonly reactions: AvatomoReaction[];
	readonly states: AvatomoState[];
}

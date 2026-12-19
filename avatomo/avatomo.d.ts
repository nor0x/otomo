// Types for avatomo 0.1.0 (avatomo.js). TypeScript picks this file up for imports of avatomo.js.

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

/** shaded (default): gradient body with darker edges; flat: same colours, no shading; mono: one-colour silhouette
 *  with the face cut out (or drawn in `paper`); outline: `color` lines on a `paper` fill. */
export type AvatomoLook = 'shaded' | 'flat' | 'mono' | 'outline';

export interface AvatomoLookOptions {
	look?: AvatomoLook;
	/** The one colour of mono and outline (default #26222e). */
	color?: string;
	/** The fill behind mono's face and outline's lines; 'none' cuts mono's face out (the default for mono). */
	paper?: string;
	/** A cartoon outline in this colour, for any look (outline draws one in `color`). */
	line?: string | null;
	lineWidth?: number;
}

export type AvatomoGaze =
	'wander' | 'pointer' | 'viewer' | 'none' | Element | AvatomoAvatar | { x: number; y: number };

export interface AvatomoOptions extends AvatomoLookOptions {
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
	readonly lookOptions: AvatomoLookOptions;
	setSeed(seed: string): this;
	setLook(options: AvatomoLookOptions): this;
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
		fn: (data: unknown, avatar: AvatomoAvatar) => void
	): this;
	off(event: string, fn?: (data: unknown, avatar: AvatomoAvatar) => void): this;
	/** A static snapshot in the current mood and look. */
	toSVG(options?: AvatomoStaticOptions): string;
	destroy(): void;
}

export interface AvatomoStaticOptions extends AvatomoLookOptions {
	mood?: AvatomoMood;
	size?: number;
	/** Where the eyes look, -1..1. */
	lookX?: number;
	lookY?: number;
	time?: number;
	/** false hides the floor shadow. */
	ground?: boolean;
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
	readonly looks: AvatomoLook[];
	readonly states: AvatomoState[];
}

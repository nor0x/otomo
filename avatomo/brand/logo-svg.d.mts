import type { Avatomo, AvatomoMood } from '../avatomo.d.ts';

/** One o of the logo: an avatomo seed, with the mood and gaze its place in the row gives it unless set. */
export interface LogoFace {
	seed: string;
	mood?: AvatomoMood;
	lookX?: number;
	lookY?: number;
}

export interface LogoOptions {
	/** The three o's, left to right (default: logoFaces). */
	faces?: readonly LogoFace[];
	/** Any SVG paint, also 'currentColor' (default: '#26222e'). */
	ink?: string;
	/** Line width of the outlined o's; 0 draws them solid with the faces cut out (default: logoLineWidth). */
	outline?: number;
	/**
	 * With `outline`: fill the o's with this colour instead of drawing them through SVG masks, which WebKit renders blurry
	 * at small sizes. Only for a logo on a background of this colour (default: none, masked).
	 */
	paper?: string | null;
	/** Prefix of the SVG's IDs, unique per logo on a page (default: 'otomo'). */
	id?: string;
}

export const logoFaces: readonly LogoFace[];
export const logoLineWidth: number;
export function logoSVG(avatomo: Avatomo, options?: LogoOptions): { svg: string; width: number; height: number };
export function randomLogoFaces(avatomo: Avatomo, random?: () => number): LogoFace[];

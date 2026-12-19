// The otomo logo's faces (spec 23 §7.1): the brand's three until someone clicks the logo, then three random ones. One
// state for every logo on the page, so the rail and the phone's top bar always show the same faces.
import { Avatomo } from './avatomo.ts';
import {
	logoFaces,
	logoSVG,
	randomLogoFaces,
	type LogoFace,
	type LogoOptions
} from '../../../../avatomo/brand/logo-svg.mjs';

let faces = $state<readonly LogoFace[]>(logoFaces);

export const logo = {
	/** The three o's of the logo, left to right. */
	get faces(): readonly LogoFace[] {
		return faces;
	},
	/** Three new random faces. */
	shuffle(random: () => number = Math.random): void {
		faces = randomLogoFaces(Avatomo, random);
	},
	/** Back to the brand's faces. */
	reset(): void {
		faces = logoFaces;
	}
};

/** The logo as SVG markup with the current faces. */
export function drawLogo(options: Omit<LogoOptions, 'faces'> = {}): {
	svg: string;
	width: number;
	height: number;
} {
	return logoSVG(Avatomo, { ...options, faces });
}

#!/usr/bin/env node
// Writes the otomo logo: the characters of the "Ink" direction of otomo.html, cropped to the wordmark and without a
// background. Every o is a static avatomo avatar drawn as line art; the t and m are the page's solid rounded strokes.
//
//   node avatomo/brand/logo.mjs           the logo, o's outlined
//   node avatomo/brand/logo.mjs --solid   the o's as solid silhouettes with the faces cut out, as on the page
//
// otomo-logo-ink.svg       ink (#26222e) for light backgrounds
// otomo-logo-reversed.svg  white for dark backgrounds
//
// The drawing is in logo-svg.mjs, which the app uses to draw its logo in the theme's colour and to shuffle its faces.
import { writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { logoLineWidth, logoSVG } from './logo-svg.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const Avatomo = createRequire(import.meta.url)('../avatomo.js');

if (process.argv[1] === fileURLToPath(import.meta.url)) {
	const outline = process.argv.includes('--solid') ? 0 : logoLineWidth;
	for (const [name, ink] of [
		['ink', '#26222e'],
		['reversed', '#ffffff']
	]) {
		const file = join(here, `otomo-logo-${name}.svg`);
		writeFileSync(file, logoSVG(Avatomo, { ink, outline }).svg + '\n');
		console.log(`wrote ${file}`);
	}
}

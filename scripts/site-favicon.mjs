#!/usr/bin/env node
// Writes the landing page's icons into site/: favicon.svg, favicon-32.png and apple-touch-icon.png. The face is the
// first o of the logo (avatomo/brand/logo-svg.mjs), as a paper silhouette with an ink face on an ink tile, the page's
// colours. Run it again when the logo's faces change; it uses the Playwright Chromium the web project installs.
//
//   node scripts/site-favicon.mjs
import { writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { logoFaces } from '../avatomo/brand/logo-svg.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const site = join(root, 'site');
const require = createRequire(join(root, 'web', 'package.json'));
const { chromium } = require('@playwright/test');
const Avatomo = require(join(root, 'avatomo', 'avatomo.js'));

const ink = '#1f1a2e';
const paper = '#f7f5fc';
const face = Avatomo.toSVG(logoFaces[0].seed, { look: 'mono', color: paper, paper: ink, mood: 'happy', lookX: 0.15, ground: false });

const browser = await chromium.launch();
const page = await browser.newPage();

// The bounds of what is drawn, from the pixels: the SVG also holds marks that are hidden until a mood shows them.
const box = await page.evaluate(async (src) => {
	const img = new Image();
	img.src = src;
	await img.decode();
	const canvas = document.createElement('canvas');
	canvas.width = canvas.height = 800;
	const g = canvas.getContext('2d');
	g.drawImage(img, 0, 0, 800, 800);
	const d = g.getImageData(0, 0, 800, 800).data;
	let [x0, y0, x1, y1] = [800, 800, -1, -1];
	for (let y = 0; y < 800; y++)
		for (let x = 0; x < 800; x++)
			if (d[(y * 800 + x) * 4 + 3] > 8) [x0, y0, x1, y1] = [Math.min(x0, x), Math.min(y0, y), Math.max(x1, x), Math.max(y1, y)];
	return { x: x0 / 4, y: y0 / 4, w: (x1 - x0 + 1) / 4, h: (y1 - y0 + 1) / 4 };
}, `data:image/svg+xml;base64,${Buffer.from(face.replace('<svg ', '<svg width="200" height="200" ')).toString('base64')}`);

// The face centred in a 64 tile, 7 in from its longer side, a touch low so the antenna has room.
const pad = 7;
const inner = 64 - 2 * pad;
const k = inner / Math.max(box.w, box.h);
const x = pad + (inner - box.w * k) / 2 - box.x * k;
const y = pad + (inner - box.h * k) / 2 - box.y * k + 1;
const body = face.replace(/^<svg[^>]*>/, '').replace(/<\/svg>$/, '');
const icon = (rx) =>
	`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="${rx}" fill="${ink}"/>` +
	`<svg x="${x.toFixed(2)}" y="${y.toFixed(2)}" width="${(200 * k).toFixed(2)}" height="${(200 * k).toFixed(2)}" ` +
	`viewBox="0 0 200 200" overflow="visible">${body}</svg></svg>\n`;

writeFileSync(join(site, 'favicon.svg'), icon(15));
// The home-screen icon fills its square: iOS rounds the corners itself.
for (const [file, size, rx] of [
	['favicon-32.png', 32, 15],
	['apple-touch-icon.png', 180, 0]
]) {
	await page.setViewportSize({ width: size, height: size });
	const src = `data:image/svg+xml;base64,${Buffer.from(icon(rx)).toString('base64')}`;
	await page.setContent(`<body style="margin:0"><img src="${src}" width="${size}" height="${size}" style="display:block"></body>`);
	await page.locator('img').evaluate((img) => img.decode());
	await page.screenshot({ path: join(site, file), omitBackground: true });
}
await browser.close();
console.log(`wrote ${['favicon.svg', 'favicon-32.png', 'apple-touch-icon.png'].map((f) => join(site, f)).join(', ')}`);

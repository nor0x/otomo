// The otomo logo as an SVG string: o, t, o, m, o in a row, where each o is an avatomo face and the t and m are the
// rounded strokes of the logo explorations (otomo.html, style "rounded", layout "inline"). Pure ES module with no DOM:
// logo.mjs writes the logo files with it, and the otomo app draws (and shuffles) its logo with it.

/** The faces of the logo files: the "Ink" direction of otomo.html (salt 0). */
export const logoFaces = [
	{ seed: 'otomo-0-Ink-16', mood: 'happy', lookX: 0.5, lookY: 0 },
	{ seed: 'otomo-0-Ink-6', mood: 'neutral', lookX: 0, lookY: -0.2 },
	{ seed: 'otomo-0-Ink-4', mood: 'happy', lookX: -0.5, lookY: 0 }
];

/** Line width of outlined o's (avatomo units, 200 per avatar): close to the weight of the t and m. */
export const logoLineWidth = 10;

// Layout of otomo.html in mark units: the x-height is 100, an o's body is 106 tall and sits 3 below the baseline.
const track = 12;
const oHeight = 106;
const overshoot = oHeight * 0.03;
const letters = {
	t: { adv: 64, d: ['M26 -128V-28Q26 -12 42 -12H52', 'M12 -88H50'] },
	m: {
		adv: 116,
		d: [
			'M12 -12V-62.7M58 -12V-62.7M104 -62.7V-12M12 -62.7C12 -96.43 58 -96.43 58 -62.7' +
				'M58 -62.7C58 -96.43 104 -96.43 104 -62.7'
		]
	}
};
// Margins around the row, the same for any faces so a shuffle never changes the logo's height. Measured over 150 random
// faces: hair, buns and antennas reach 150 above the baseline, bodies and outlines up to 22 past the left of their box
// and 18 past the right, and 13 below the baseline.
const top = -158;
const bottom = 14;
const left = 24;
const right = 20;

const r2 = (v) => Math.round(v * 100) / 100;
const gazes = [
	[0.5, 0],
	[0, -0.2],
	[-0.5, 0]
];
const moods = ['happy', 'neutral', 'happy'];
const roundish = ['round', 'gumdrop', 'bean', 'lumpy'];

/**
 * The avatar's SVG with its IDs (and every reference to them) prefixed. avatomo derives the IDs from the seed and the
 * options, so the same face twice on a page (the app's rail and top bar) would share them, and a reference resolves to
 * the first copy: one inside a hidden logo leaves the visible faces without their clip paths and gradients.
 */
function scopeIds(svg, prefix) {
	const ids = new Set([...svg.matchAll(/\bid="([^"]+)"/g)].map((m) => m[1]));
	return svg.replace(/(\bid="|#)([\w-]+)/g, (all, lead, name) => (ids.has(name) ? `${lead}${prefix}-${name}` : all));
}

/** The box of an avatar's body path (cubic Béziers), in avatomo units. */
function bodyBox(svg) {
	const d = /data-a="body" d="([^"]+)"/.exec(svg)[1];
	const v = d.match(/-?\d+(?:\.\d+)?/g).map(Number);
	let px = v[0],
		py = v[1],
		x0 = px,
		x1 = px,
		y0 = py,
		y1 = py;
	for (let i = 2; i + 5 < v.length; i += 6) {
		const [ax, ay, bx, by, cx, cy] = v.slice(i, i + 6);
		for (let t = 0; t <= 1; t += 0.05) {
			const u = 1 - t;
			const x = u * u * u * px + 3 * u * u * t * ax + 3 * u * t * t * bx + t * t * t * cx;
			const y = u * u * u * py + 3 * u * u * t * ay + 3 * u * t * t * by + t * t * t * cy;
			x0 = Math.min(x0, x);
			x1 = Math.max(x1, x);
			y0 = Math.min(y0, y);
			y1 = Math.max(y1, y);
		}
		px = cx;
		py = cy;
	}
	return { x0, y0, x1, y1 };
}

/**
 * The logo. `outline` draws the o's as line art of that width, each as a mask (white lines on black paper) filled with
 * the ink, so its inside is see-through and the lines behind its body stay hidden; 0 draws solid o's with the faces cut
 * out. `paper` (with `outline`) fills each o with that colour instead of the mask: the same drawing without SVG masks, which
 * WebKit renders blurry at small sizes, for a logo that always sits on a background of that colour. `id` prefixes the
 * SVG's IDs. Returns the SVG and its view box size.
 */
export function logoSVG(
	Avatomo,
	{ faces = logoFaces, ink = '#26222e', outline = logoLineWidth, paper = null, id = 'otomo' } = {}
) {
	let x = 0;
	let mark = '';
	let o = 0;
	for (const ch of ['o', 't', 'o', 'm', 'o']) {
		if (ch !== 'o') {
			const letter = letters[ch];
			const paths = letter.d.map(
				(d) =>
					`<path d="${d}" fill="none" stroke="${ink}" stroke-width="24" stroke-linecap="round" stroke-linejoin="round"/>`
			);
			mark += `<g transform="translate(${r2(x)} 0)">${paths.join('')}</g>`;
			x += letter.adv + track;
			continue;
		}
		const face = faces[o];
		const pose = { mood: face.mood ?? moods[o], lookX: face.lookX ?? gazes[o][0], lookY: face.lookY ?? gazes[o][1], ground: false };
		const masked = outline && !paper;
		const look = !outline
			? { look: 'mono', color: ink }
			: masked
				? { look: 'outline', color: '#ffffff', paper: '#000000', lineWidth: outline }
				: { look: 'outline', color: ink, paper, lineWidth: outline };
		const svg = scopeIds(Avatomo.toSVG(face.seed, { ...pose, ...look }), `${id}-o${o}`);
		const box = bodyBox(svg);
		const k = oHeight / (box.y1 - box.y0);
		const size = 200 * k;
		const inner = masked
			? `<mask id="${id}-o${o}-lines" maskUnits="userSpaceOnUse" x="-300" y="-300" width="800" height="800">` +
				`<rect x="-300" y="-300" width="800" height="800" fill="#000"/>${svg}</mask>` +
				`<rect x="-300" y="-300" width="800" height="800" fill="${ink}" mask="url(#${id}-o${o}-lines)"/>`
			: svg;
		mark +=
			`<g transform="translate(${r2(x)} 0)"><svg id="${id}-o${o}" x="${r2(-box.x0 * k)}" y="${r2(overshoot - box.y1 * k)}" ` +
			`width="${r2(size)}" height="${r2(size)}" overflow="visible">${inner}</svg></g>`;
		x += (box.x1 - box.x0) * k + track;
		o++;
	}
	const width = r2(left + x - track + right);
	const height = bottom - top;
	return {
		svg:
			`<svg xmlns="http://www.w3.org/2000/svg" viewBox="${-left} ${top} ${width} ${height}" role="img" aria-label="otomo">` +
			`<g id="${id}-mark">${mark}</g></svg>`,
		width,
		height
	};
}

/**
 * Three different random faces that fit the logo: rounded bodies with two eyes, the faces otomo.html picks for its
 * logos. `random` returns numbers in [0, 1).
 */
export function randomLogoFaces(Avatomo, random = Math.random) {
	const faces = [];
	const used = new Set();
	while (faces.length < 3) {
		const seed = `otomo-${Math.floor(random() * 36 ** 8).toString(36)}`;
		if (used.has(seed)) continue;
		const traits = Avatomo.traits(seed);
		if (!roundish.includes(traits.shape.family) || traits.face.cyclops) continue;
		used.add(seed);
		faces.push({ seed });
	}
	return faces;
}

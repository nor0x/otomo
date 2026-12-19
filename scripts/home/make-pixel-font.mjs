#!/usr/bin/env node
// Builds "Otomo Pixel", the pixel font of the built-in Pixel party theme (spec 26 §6.2), as WOFF2:
//   node scripts/home/make-pixel-font.mjs [out.woff2]
// The glyphs below are drawn for otomo (5×7 pixels on a 6-pixel advance, descenders 2 pixels) and licensed under the
// SIL Open Font License 1.1 (see src/Otomo.Server/Home/BuiltIn/README.md). The script writes TrueType tables and wraps
// them in WOFF2 with the null transform, compressed by Node's own Brotli, so it needs no font tooling.
import { writeFileSync } from 'node:fs';
import { brotliCompressSync, constants } from 'node:zlib';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const out =
	process.argv[2] ??
	join(dirname(fileURLToPath(import.meta.url)), '../../src/Otomo.Server/Home/BuiltIn/assets/fonts/otomo-pixel.woff2');

// Rows top to bottom: 7 rows from cap height to the baseline, then up to 2 rows of descender. '#' is ink.
const G = {
	' ': [],
	'!': ['..#..', '..#..', '..#..', '..#..', '..#..', '.....', '..#..'],
	'"': ['.#.#.', '.#.#.', '.....', '.....', '.....', '.....', '.....'],
	'#': ['.#.#.', '.#.#.', '#####', '.#.#.', '#####', '.#.#.', '.#.#.'],
	$: ['..#..', '.####', '#.#..', '.###.', '..#.#', '####.', '..#..'],
	'%': ['##...', '##..#', '...#.', '..#..', '.#...', '#..##', '...##'],
	'&': ['.##..', '#..#.', '#.#..', '.#...', '#.#.#', '#..#.', '.##.#'],
	"'": ['..#..', '..#..', '.....', '.....', '.....', '.....', '.....'],
	'(': ['...#.', '..#..', '.#...', '.#...', '.#...', '..#..', '...#.'],
	')': ['.#...', '..#..', '...#.', '...#.', '...#.', '..#..', '.#...'],
	'*': ['.....', '..#..', '#.#.#', '.###.', '#.#.#', '..#..', '.....'],
	'+': ['.....', '..#..', '..#..', '#####', '..#..', '..#..', '.....'],
	',': ['.....', '.....', '.....', '.....', '.....', '..#..', '..#..', '.#...'],
	'-': ['.....', '.....', '.....', '#####', '.....', '.....', '.....'],
	'.': ['.....', '.....', '.....', '.....', '.....', '.##..', '.##..'],
	'/': ['.....', '....#', '...#.', '..#..', '.#...', '#....', '.....'],
	0: ['.###.', '#...#', '#..##', '#.#.#', '##..#', '#...#', '.###.'],
	1: ['..#..', '.##..', '..#..', '..#..', '..#..', '..#..', '.###.'],
	2: ['.###.', '#...#', '....#', '...#.', '..#..', '.#...', '#####'],
	3: ['#####', '...#.', '..#..', '...#.', '....#', '#...#', '.###.'],
	4: ['...#.', '..##.', '.#.#.', '#..#.', '#####', '...#.', '...#.'],
	5: ['#####', '#....', '####.', '....#', '....#', '#...#', '.###.'],
	6: ['..##.', '.#...', '#....', '####.', '#...#', '#...#', '.###.'],
	7: ['#####', '....#', '...#.', '..#..', '.#...', '.#...', '.#...'],
	8: ['.###.', '#...#', '#...#', '.###.', '#...#', '#...#', '.###.'],
	9: ['.###.', '#...#', '#...#', '.####', '....#', '...#.', '.##..'],
	':': ['.....', '.##..', '.##..', '.....', '.##..', '.##..', '.....'],
	';': ['.....', '.##..', '.##..', '.....', '.##..', '.##..', '..#..', '.#...'],
	'<': ['...#.', '..#..', '.#...', '#....', '.#...', '..#..', '...#.'],
	'=': ['.....', '.....', '#####', '.....', '#####', '.....', '.....'],
	'>': ['.#...', '..#..', '...#.', '....#', '...#.', '..#..', '.#...'],
	'?': ['.###.', '#...#', '....#', '...#.', '..#..', '.....', '..#..'],
	'@': ['.###.', '#...#', '#.###', '#.#.#', '#.###', '#....', '.####'],
	A: ['.###.', '#...#', '#...#', '#####', '#...#', '#...#', '#...#'],
	B: ['####.', '#...#', '#...#', '####.', '#...#', '#...#', '####.'],
	C: ['.###.', '#...#', '#....', '#....', '#....', '#...#', '.###.'],
	D: ['###..', '#..#.', '#...#', '#...#', '#...#', '#..#.', '###..'],
	E: ['#####', '#....', '#....', '####.', '#....', '#....', '#####'],
	F: ['#####', '#....', '#....', '####.', '#....', '#....', '#....'],
	G: ['.###.', '#...#', '#....', '#.###', '#...#', '#...#', '.####'],
	H: ['#...#', '#...#', '#...#', '#####', '#...#', '#...#', '#...#'],
	I: ['.###.', '..#..', '..#..', '..#..', '..#..', '..#..', '.###.'],
	J: ['..###', '...#.', '...#.', '...#.', '...#.', '#..#.', '.##..'],
	K: ['#...#', '#..#.', '#.#..', '##...', '#.#..', '#..#.', '#...#'],
	L: ['#....', '#....', '#....', '#....', '#....', '#....', '#####'],
	M: ['#...#', '##.##', '#.#.#', '#.#.#', '#...#', '#...#', '#...#'],
	N: ['#...#', '#...#', '##..#', '#.#.#', '#..##', '#...#', '#...#'],
	O: ['.###.', '#...#', '#...#', '#...#', '#...#', '#...#', '.###.'],
	P: ['####.', '#...#', '#...#', '####.', '#....', '#....', '#....'],
	Q: ['.###.', '#...#', '#...#', '#...#', '#.#.#', '#..#.', '.##.#'],
	R: ['####.', '#...#', '#...#', '####.', '#.#..', '#..#.', '#...#'],
	S: ['.####', '#....', '#....', '.###.', '....#', '....#', '####.'],
	T: ['#####', '..#..', '..#..', '..#..', '..#..', '..#..', '..#..'],
	U: ['#...#', '#...#', '#...#', '#...#', '#...#', '#...#', '.###.'],
	V: ['#...#', '#...#', '#...#', '#...#', '#...#', '.#.#.', '..#..'],
	W: ['#...#', '#...#', '#...#', '#.#.#', '#.#.#', '#.#.#', '.#.#.'],
	X: ['#...#', '#...#', '.#.#.', '..#..', '.#.#.', '#...#', '#...#'],
	Y: ['#...#', '#...#', '.#.#.', '..#..', '..#..', '..#..', '..#..'],
	Z: ['#####', '....#', '...#.', '..#..', '.#...', '#....', '#####'],
	'[': ['.###.', '.#...', '.#...', '.#...', '.#...', '.#...', '.###.'],
	'\\': ['.....', '#....', '.#...', '..#..', '...#.', '....#', '.....'],
	']': ['.###.', '...#.', '...#.', '...#.', '...#.', '...#.', '.###.'],
	'^': ['..#..', '.#.#.', '#...#', '.....', '.....', '.....', '.....'],
	_: ['.....', '.....', '.....', '.....', '.....', '.....', '#####'],
	'`': ['.#...', '..#..', '.....', '.....', '.....', '.....', '.....'],
	a: ['.....', '.....', '.###.', '....#', '.####', '#...#', '.####'],
	b: ['#....', '#....', '#.##.', '##..#', '#...#', '#...#', '####.'],
	c: ['.....', '.....', '.###.', '#....', '#....', '#...#', '.###.'],
	d: ['....#', '....#', '.##.#', '#..##', '#...#', '#...#', '.####'],
	e: ['.....', '.....', '.###.', '#...#', '#####', '#....', '.###.'],
	f: ['..##.', '.#..#', '.#...', '###..', '.#...', '.#...', '.#...'],
	g: ['.....', '.....', '.####', '#...#', '#...#', '.####', '....#', '....#', '.###.'],
	h: ['#....', '#....', '#.##.', '##..#', '#...#', '#...#', '#...#'],
	i: ['..#..', '.....', '.##..', '..#..', '..#..', '..#..', '.###.'],
	j: ['...#.', '.....', '..##.', '...#.', '...#.', '...#.', '...#.', '#..#.', '.##..'],
	k: ['#....', '#....', '#..#.', '#.#..', '##...', '#.#..', '#..#.'],
	l: ['.##..', '..#..', '..#..', '..#..', '..#..', '..#..', '.###.'],
	m: ['.....', '.....', '##.#.', '#.#.#', '#.#.#', '#...#', '#...#'],
	n: ['.....', '.....', '#.##.', '##..#', '#...#', '#...#', '#...#'],
	o: ['.....', '.....', '.###.', '#...#', '#...#', '#...#', '.###.'],
	p: ['.....', '.....', '####.', '#...#', '#...#', '####.', '#....', '#....', '#....'],
	q: ['.....', '.....', '.####', '#...#', '#...#', '.####', '....#', '....#', '....#'],
	r: ['.....', '.....', '#.##.', '##..#', '#....', '#....', '#....'],
	s: ['.....', '.....', '.####', '#....', '.###.', '....#', '####.'],
	t: ['.#...', '.#...', '###..', '.#...', '.#...', '.#..#', '..##.'],
	u: ['.....', '.....', '#...#', '#...#', '#...#', '#..##', '.##.#'],
	v: ['.....', '.....', '#...#', '#...#', '#...#', '.#.#.', '..#..'],
	w: ['.....', '.....', '#...#', '#...#', '#.#.#', '#.#.#', '.#.#.'],
	x: ['.....', '.....', '#...#', '.#.#.', '..#..', '.#.#.', '#...#'],
	y: ['.....', '.....', '#...#', '#...#', '#...#', '.####', '....#', '....#', '.###.'],
	z: ['.....', '.....', '#####', '...#.', '..#..', '.#...', '#####'],
	'{': ['...#.', '..#..', '..#..', '.#...', '..#..', '..#..', '...#.'],
	'|': ['..#..', '..#..', '..#..', '..#..', '..#..', '..#..', '..#..'],
	'}': ['.#...', '..#..', '..#..', '...#.', '..#..', '..#..', '.#...'],
	'~': ['.....', '.....', '.#...', '#.#.#', '...#.', '.....', '.....']
};
// .notdef: a hollow box.
const NOTDEF = ['#####', '#...#', '#...#', '#...#', '#...#', '#...#', '#####'];

const PX = 100; // font units per pixel
const ADVANCE = 6 * PX;
const ASCENT = 8 * PX;
const DESCENT = 2 * PX;

/** The outline of a bitmap as closed loops of points (clockwise outside, counter-clockwise holes). */
function trace(rows) {
	const ink = (x, r) => r >= 0 && r < rows.length && x >= 0 && x < 5 && rows[r][x] === '#';
	// Directed unit edges around each ink pixel, clockwise with y up; shared edges cancel.
	const edges = new Map();
	const key = (a, b) => `${a[0]},${a[1]}>${b[0]},${b[1]}`;
	const add = (a, b) => {
		const back = key(b, a);
		if (edges.has(back)) edges.delete(back);
		else edges.set(key(a, b), [a, b]);
	};
	for (let r = 0; r < rows.length; r++) {
		for (let x = 0; x < 5; x++) {
			if (!ink(x, r)) continue;
			const y0 = 6 - r; // bottom of the pixel, in pixels above the baseline
			const y1 = y0 + 1;
			add([x, y0], [x, y1]);
			add([x, y1], [x + 1, y1]);
			add([x + 1, y1], [x + 1, y0]);
			add([x + 1, y0], [x, y0]);
		}
	}
	const from = new Map();
	for (const [k, [a, b]] of edges) {
		const at = `${a[0]},${a[1]}`;
		(from.get(at) ?? from.set(at, []).get(at)).push({ k, a, b });
	}
	const loops = [];
	const used = new Set();
	for (const [k, [a0, b0]] of edges) {
		if (used.has(k)) continue;
		const loop = [a0];
		used.add(k);
		let prev = a0;
		let cur = b0;
		while (!(cur[0] === a0[0] && cur[1] === a0[1])) {
			loop.push(cur);
			const options = from.get(`${cur[0]},${cur[1]}`).filter((e) => !used.has(e.k));
			// Where two loops touch at a corner, keep turning right so each loop stays simple.
			const dir = [cur[0] - prev[0], cur[1] - prev[1]];
			const right = [dir[1], -dir[0]];
			const next =
				options.find((e) => e.b[0] - cur[0] === right[0] && e.b[1] - cur[1] === right[1]) ??
				options.find((e) => e.b[0] - cur[0] === dir[0] && e.b[1] - cur[1] === dir[1]) ??
				options[0];
			used.add(next.k);
			prev = cur;
			cur = next.b;
		}
		// Drop points in the middle of straight runs.
		const simple = loop.filter((p, i) => {
			const a = loop[(i - 1 + loop.length) % loop.length];
			const b = loop[(i + 1) % loop.length];
			return (p[0] - a[0]) * (b[1] - p[1]) !== (p[1] - a[1]) * (b[0] - p[0]);
		});
		loops.push(simple.map(([x, y]) => [x * PX, y * PX]));
	}
	return loops;
}

/** A simple TrueType glyph: header, end points, no instructions, on-curve points with 16-bit deltas. */
function glyf(loops) {
	if (loops.length === 0) return { bytes: Buffer.alloc(0), points: 0, contours: 0, box: null };
	const pts = loops.flat();
	const box = [
		Math.min(...pts.map((p) => p[0])),
		Math.min(...pts.map((p) => p[1])),
		Math.max(...pts.map((p) => p[0])),
		Math.max(...pts.map((p) => p[1]))
	];
	const parts = [];
	const head = Buffer.alloc(10);
	head.writeInt16BE(loops.length, 0);
	box.forEach((v, i) => head.writeInt16BE(v, 2 + i * 2));
	parts.push(head);
	const ends = Buffer.alloc(loops.length * 2);
	let end = -1;
	loops.forEach((l, i) => ends.writeUInt16BE((end += l.length), i * 2));
	parts.push(ends, Buffer.from([0, 0]), Buffer.alloc(pts.length, 0x01));
	const xs = Buffer.alloc(pts.length * 2);
	const ys = Buffer.alloc(pts.length * 2);
	let px = 0;
	let py = 0;
	pts.forEach(([x, y], i) => {
		xs.writeInt16BE(x - px, i * 2);
		ys.writeInt16BE(y - py, i * 2);
		px = x;
		py = y;
	});
	parts.push(xs, ys);
	return { bytes: Buffer.concat(parts), points: pts.length, contours: loops.length, box };
}

const chars = Object.keys(G).sort((a, b) => a.codePointAt(0) - b.codePointAt(0));
for (let c = 32; c <= 126; c++) {
	if (!(String.fromCodePoint(c) in G)) throw new Error(`missing glyph ${String.fromCodePoint(c)}`);
}
for (const [c, rows] of Object.entries(G)) {
	if (rows.some((r) => r.length !== 5) || rows.length > 9 || (rows.length > 0 && rows.length < 7))
		throw new Error(`bad glyph ${c}`);
}
const glyphs = [glyf(trace(NOTDEF)), ...chars.map((c) => glyf(trace(G[c])))];
const numGlyphs = glyphs.length;
const pad4 = (b) => Buffer.concat([b, Buffer.alloc((4 - (b.length % 4)) % 4)]);

const glyfTable = Buffer.concat(glyphs.map((g) => pad4(g.bytes)));
const loca = Buffer.alloc((numGlyphs + 1) * 4);
let offset = 0;
glyphs.forEach((g, i) => {
	loca.writeUInt32BE(offset, i * 4);
	offset += pad4(g.bytes).length;
});
loca.writeUInt32BE(offset, numGlyphs * 4);

const boxes = glyphs.filter((g) => g.box).map((g) => g.box);
const fontBox = [
	Math.min(...boxes.map((b) => b[0])),
	Math.min(...boxes.map((b) => b[1])),
	Math.max(...boxes.map((b) => b[2])),
	Math.max(...boxes.map((b) => b[3]))
];

const head = Buffer.alloc(54);
head.writeUInt32BE(0x00010000, 0); // version
head.writeUInt32BE(0x00010000, 4); // fontRevision 1.0
head.writeUInt32BE(0, 8); // checkSumAdjustment, set below
head.writeUInt32BE(0x5f0f3cf5, 12);
head.writeUInt16BE(0b1011, 16); // baseline at 0, lsb at 0, integer scaling
head.writeUInt16BE(1000, 18); // unitsPerEm
// created and modified: 2026-01-01 (seconds since 1904-01-01)
const stamp = BigInt(Date.UTC(2026, 0, 1) / 1000 + 2082844800);
head.writeBigUInt64BE(stamp, 20);
head.writeBigUInt64BE(stamp, 28);
fontBox.forEach((v, i) => head.writeInt16BE(v, 36 + i * 2));
head.writeUInt16BE(0, 44); // macStyle
head.writeUInt16BE(6, 46); // lowestRecPPEM
head.writeInt16BE(2, 48); // fontDirectionHint
head.writeInt16BE(1, 50); // indexToLocFormat: long
head.writeInt16BE(0, 52);

const hhea = Buffer.alloc(36);
hhea.writeUInt32BE(0x00010000, 0);
hhea.writeInt16BE(ASCENT, 4);
hhea.writeInt16BE(-DESCENT, 6);
hhea.writeInt16BE(0, 8); // lineGap
hhea.writeUInt16BE(ADVANCE, 10);
hhea.writeInt16BE(fontBox[0], 12); // minLeftSideBearing
hhea.writeInt16BE(0, 14); // minRightSideBearing
hhea.writeInt16BE(fontBox[2], 16); // xMaxExtent
hhea.writeInt16BE(1, 18); // caretSlopeRise
hhea.writeUInt16BE(numGlyphs, 34);

const hmtx = Buffer.alloc(numGlyphs * 4);
glyphs.forEach((g, i) => {
	hmtx.writeUInt16BE(ADVANCE, i * 4);
	hmtx.writeInt16BE(g.box ? g.box[0] : 0, i * 4 + 2);
});

const maxp = Buffer.alloc(32);
maxp.writeUInt32BE(0x00010000, 0);
maxp.writeUInt16BE(numGlyphs, 4);
maxp.writeUInt16BE(Math.max(...glyphs.map((g) => g.points)), 6);
maxp.writeUInt16BE(Math.max(...glyphs.map((g) => g.contours)), 8);
maxp.writeUInt16BE(2, 14); // maxZones

// cmap: format 4, one segment for U+0020–U+007E (glyph 1 is the space), then the end segment.
const segs = [
	[32, 126, 1 - 32],
	[0xffff, 0xffff, 1]
];
const segX2 = segs.length * 2;
const searchRange = 2 * 2 ** Math.floor(Math.log2(segs.length));
const f4 = Buffer.alloc(16 + segs.length * 8);
f4.writeUInt16BE(4, 0);
f4.writeUInt16BE(f4.length, 2);
f4.writeUInt16BE(segX2, 6);
f4.writeUInt16BE(searchRange, 8);
f4.writeUInt16BE(Math.log2(searchRange / 2), 10);
f4.writeUInt16BE(segX2 - searchRange, 12);
segs.forEach(([, end], i) => f4.writeUInt16BE(end, 14 + i * 2));
segs.forEach(([start], i) => f4.writeUInt16BE(start, 16 + segX2 + i * 2));
segs.forEach(([, , delta], i) => f4.writeUInt16BE((delta + 65536) % 65536, 16 + segX2 * 2 + i * 2));
const cmap = Buffer.concat([
	Buffer.from([0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 20, 0, 3, 0, 1, 0, 0, 0, 20]),
	f4
]);

const names = [
	[0, 'Copyright 2026 the otomo authors'],
	[1, 'Otomo Pixel'],
	[2, 'Regular'],
	[3, 'otomo: Otomo Pixel: 2026'],
	[4, 'Otomo Pixel'],
	[5, 'Version 1.0'],
	[6, 'OtomoPixel-Regular'],
	[13, 'This Font Software is licensed under the SIL Open Font License, Version 1.1.'],
	[14, 'https://openfontlicense.org']
];
const nameStrings = names.map(([, s]) => Buffer.from(s, 'utf16le').swap16());
const name = Buffer.alloc(6 + names.length * 12);
name.writeUInt16BE(0, 0);
name.writeUInt16BE(names.length, 2);
name.writeUInt16BE(name.length, 4);
let nameOffset = 0;
names.forEach(([id], i) => {
	const at = 6 + i * 12;
	name.writeUInt16BE(3, at);
	name.writeUInt16BE(1, at + 2);
	name.writeUInt16BE(0x0409, at + 4);
	name.writeUInt16BE(id, at + 6);
	name.writeUInt16BE(nameStrings[i].length, at + 8);
	name.writeUInt16BE(nameOffset, at + 10);
	nameOffset += nameStrings[i].length;
});
const nameTable = Buffer.concat([name, ...nameStrings]);

const os2 = Buffer.alloc(96);
os2.writeUInt16BE(4, 0); // version
os2.writeInt16BE(ADVANCE, 2); // xAvgCharWidth
os2.writeUInt16BE(400, 4);
os2.writeUInt16BE(5, 6); // medium width
os2.writeUInt16BE(0, 8); // fsType: installable
[650, 600, 0, 75, 650, 600, 0, 350, 50, 250].forEach((v, i) => os2.writeInt16BE(v, 10 + i * 2));
os2.writeInt16BE(0, 30); // sFamilyClass
os2.writeUInt32BE(1, 42); // ulUnicodeRange1: Basic Latin
os2.write('OTMO', 58, 'latin1'); // achVendID
os2.writeUInt16BE(0x40 | 0x80, 62); // fsSelection: regular, use typo metrics
os2.writeUInt16BE(32, 64);
os2.writeUInt16BE(126, 66);
os2.writeInt16BE(ASCENT, 68); // sTypoAscender
os2.writeInt16BE(-DESCENT, 70);
os2.writeInt16BE(0, 72);
os2.writeUInt16BE(ASCENT, 74); // usWinAscent
os2.writeUInt16BE(DESCENT, 76);
os2.writeUInt32BE(1, 78); // ulCodePageRange1: Latin 1
os2.writeInt16BE(5 * PX, 86); // sxHeight
os2.writeInt16BE(7 * PX, 88); // sCapHeight
os2.writeUInt16BE(0, 90);
os2.writeUInt16BE(32, 92);
os2.writeUInt16BE(1, 94);

const post = Buffer.alloc(32);
post.writeUInt32BE(0x00030000, 0);
post.writeInt16BE(-DESCENT / 2, 8); // underlinePosition
post.writeInt16BE(PX, 10); // underlineThickness
post.writeUInt32BE(1, 12); // isFixedPitch

const tables = {
	'OS/2': os2,
	cmap,
	glyf: glyfTable,
	head,
	hhea,
	hmtx,
	loca,
	maxp,
	name: nameTable,
	post
};
const tags = Object.keys(tables).sort();

const checksum = (b) => {
	const p = pad4(b);
	let sum = 0;
	for (let i = 0; i < p.length; i += 4) sum = (sum + p.readUInt32BE(i)) >>> 0;
	return sum;
};
// The TrueType file, for the head checksum and the WOFF2 header's totalSfntSize.
const sfnt = () => {
	const dir = Buffer.alloc(12 + tags.length * 16);
	dir.writeUInt32BE(0x00010000, 0);
	dir.writeUInt16BE(tags.length, 4);
	const sr = 16 * 2 ** Math.floor(Math.log2(tags.length));
	dir.writeUInt16BE(sr, 6);
	dir.writeUInt16BE(Math.log2(sr / 16), 8);
	dir.writeUInt16BE(tags.length * 16 - sr, 10);
	let at = dir.length;
	tags.forEach((tag, i) => {
		const t = tables[tag];
		dir.write(tag.padEnd(4), 12 + i * 16, 'latin1');
		dir.writeUInt32BE(checksum(t), 16 + i * 16);
		dir.writeUInt32BE(at, 20 + i * 16);
		dir.writeUInt32BE(t.length, 24 + i * 16);
		at += pad4(t).length;
	});
	return Buffer.concat([dir, ...tags.map((t) => pad4(tables[t]))]);
};
head.writeUInt32BE((0xb1b0afba - checksum(sfnt())) >>> 0, 8);
const ttf = sfnt();

// WOFF2 (https://www.w3.org/TR/WOFF2/): known table tags by index, null transforms, one Brotli stream.
const KNOWN = ['cmap', 'head', 'hhea', 'hmtx', 'maxp', 'name', 'OS/2', 'post', 'cvt ', 'fpgm', 'glyf', 'loca'];
const base128 = (n) => {
	const bytes = [];
	do {
		bytes.unshift(n & 0x7f);
		n >>>= 7;
	} while (n > 0);
	return Buffer.from(bytes.map((b, i) => (i < bytes.length - 1 ? b | 0x80 : b)));
};
const directory = Buffer.concat(
	tags.map((tag) => {
		const index = KNOWN.indexOf(tag);
		if (index < 0) throw new Error(`unknown tag ${tag}`);
		// glyf and loca: transform version 3 is the null transform; for other tables it is version 0.
		const version = tag === 'glyf' || tag === 'loca' ? 3 : 0;
		return Buffer.concat([Buffer.from([index | (version << 6)]), base128(tables[tag].length)]);
	})
);
const compressed = brotliCompressSync(Buffer.concat(tags.map((t) => tables[t])), {
	params: { [constants.BROTLI_PARAM_QUALITY]: 11, [constants.BROTLI_PARAM_MODE]: constants.BROTLI_MODE_FONT }
});
const header = Buffer.alloc(48);
header.write('wOF2', 0, 'latin1');
header.writeUInt32BE(0x00010000, 4);
header.writeUInt16BE(tags.length, 12);
header.writeUInt32BE(ttf.length, 16); // totalSfntSize
header.writeUInt32BE(compressed.length, 20);
header.writeUInt16BE(1, 24); // majorVersion
const body = Buffer.concat([header, directory, compressed]);
const woff2 = pad4(body);
woff2.writeUInt32BE(woff2.length, 8);
writeFileSync(out, woff2);
console.log(`${out}: ${numGlyphs} glyphs, ${woff2.length} bytes (TrueType ${ttf.length})`);

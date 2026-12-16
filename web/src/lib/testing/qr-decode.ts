/**
 * Tests only: reads the text of a QR code drawn by `components/qr-code.svelte` (one SVG path of 1×1 squares with a
 * quiet zone of 4 modules), following ISO/IEC 18004 and independent of the encoder that drew it: format information,
 * function patterns, unmasking, the codeword zigzag, de-interleaving the blocks, and numeric, alphanumeric and byte
 * segments. Versions 1–10, no error correction: a test code has no damaged modules. Throws when anything does not fit.
 */

// Error correction codewords per block and number of blocks, by level and version (1–10; index 0 unused).
const eccPerBlock: Record<Level, number[]> = {
	L: [0, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18],
	M: [0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26],
	Q: [0, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24],
	H: [0, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28]
};
const blockCount: Record<Level, number[]> = {
	L: [0, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4],
	M: [0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5],
	Q: [0, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8],
	H: [0, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8]
};

export type Level = 'L' | 'M' | 'Q' | 'H';
export interface DecodedQr {
	text: string;
	version: number;
	level: Level;
	mask: number;
}

const levelBits: Record<number, Level> = { 1: 'L', 0: 'M', 3: 'Q', 2: 'H' };

const masks: ((x: number, y: number) => boolean)[] = [
	(x, y) => (x + y) % 2 === 0,
	(_x, y) => y % 2 === 0,
	(x) => x % 3 === 0,
	(x, y) => (x + y) % 3 === 0,
	(x, y) => (Math.floor(x / 3) + Math.floor(y / 2)) % 2 === 0,
	(x, y) => ((x * y) % 2) + ((x * y) % 3) === 0,
	(x, y) => (((x * y) % 2) + ((x * y) % 3)) % 2 === 0,
	(x, y) => (((x + y) % 2) + ((x * y) % 3)) % 2 === 0
];

/** The 15-bit format word of a level's bits and a mask, with its BCH code and the fixed XOR pattern. */
function formatWord(data: number): number {
	let rem = data;
	for (let i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >>> 9) * 0x537);
	return ((data << 10) | rem) ^ 0x5412;
}

function alignmentPositions(version: number, size: number): number[] {
	if (version === 1) return [];
	const count = Math.floor(version / 7) + 2;
	const step = Math.ceil((version * 4 + 4) / (count * 2 - 2)) * 2;
	const result = [6];
	for (let pos = size - 7; result.length < count; pos -= step) result.splice(1, 0, pos);
	return result;
}

function rawDataModules(version: number): number {
	let result = (16 * version + 128) * version + 64;
	if (version >= 2) {
		const count = Math.floor(version / 7) + 2;
		result -= (25 * count - 10) * count - 55;
		if (version >= 7) result -= 36;
	}
	return result;
}

/** The module matrix (row-major, `true` = dark) of an SVG drawn by `qr-code.svelte`, without its quiet zone. */
export function readSvgModules(svg: SVGSVGElement, border = 4): boolean[][] {
	const total = Number(svg.dataset.modules);
	const d = svg.querySelector('path')?.getAttribute('d') ?? '';
	const size = total - 2 * border;
	const matrix = Array.from({ length: size }, () => Array<boolean>(size).fill(false));
	for (const [, x, y] of d.matchAll(/M(\d+) (\d+)h1v1h-1z/g)) {
		const col = Number(x) - border;
		const row = Number(y) - border;
		if (col < 0 || row < 0 || col >= size || row >= size)
			throw new Error('a dark module in the quiet zone');
		matrix[row][col] = true;
	}
	return matrix;
}

/** Decodes a module matrix (row-major, `true` = dark). */
export function decodeQr(matrix: boolean[][]): DecodedQr {
	const size = matrix.length;
	const version = (size - 17) / 4;
	if (!Number.isInteger(version) || version < 1 || version > 10)
		throw new Error(`unsupported size ${size}`);
	const dark = (x: number, y: number) => matrix[y][x];

	// Format information, first copy, around the top-left finder (bit 0 first).
	const formatCells: [number, number][] = [];
	for (let i = 0; i <= 5; i++) formatCells.push([8, i]);
	formatCells.push([8, 7], [8, 8], [7, 8]);
	for (let i = 9; i < 15; i++) formatCells.push([14 - i, 8]);
	const word = formatCells.reduce((bits, [x, y], i) => bits | (dark(x, y) ? 1 << i : 0), 0);
	const data = Array.from({ length: 32 }, (_, d) => d).find((d) => formatWord(d) === word);
	if (data === undefined) throw new Error('no valid format information');
	const level = levelBits[data >>> 3];
	const mask = data & 7;

	// Function patterns: finders with separators, timing, alignment, both format copies, version information.
	const fn = Array.from({ length: size }, () => Array<boolean>(size).fill(false));
	const mark = (x: number, y: number) => {
		if (x >= 0 && y >= 0 && x < size && y < size) fn[y][x] = true;
	};
	for (let i = 0; i < size; i++) {
		mark(6, i);
		mark(i, 6);
	}
	for (const [cx, cy] of [
		[3, 3],
		[size - 4, 3],
		[3, size - 4]
	]) {
		for (let dy = -4; dy <= 4; dy++) for (let dx = -4; dx <= 4; dx++) mark(cx + dx, cy + dy);
	}
	const align = alignmentPositions(version, size);
	for (let i = 0; i < align.length; i++) {
		for (let j = 0; j < align.length; j++) {
			const corner =
				(i === 0 && j === 0) ||
				(i === 0 && j === align.length - 1) ||
				(i === align.length - 1 && j === 0);
			if (corner) continue;
			for (let dy = -2; dy <= 2; dy++)
				for (let dx = -2; dx <= 2; dx++) mark(align[i] + dx, align[j] + dy);
		}
	}
	for (let i = 0; i <= 8; i++) {
		mark(8, i);
		mark(i, 8);
	}
	for (let i = 0; i < 8; i++) {
		mark(size - 1 - i, 8);
		mark(8, size - 1 - i);
	}
	if (version >= 7) {
		for (let i = 0; i < 18; i++) {
			const a = size - 11 + (i % 3);
			const b = Math.floor(i / 3);
			mark(a, b);
			mark(b, a);
		}
	}

	// Codewords in the zigzag from the bottom right, unmasked.
	const rawCodewords = Math.floor(rawDataModules(version) / 8);
	const codewords = new Uint8Array(rawCodewords);
	let bit = 0;
	for (let right = size - 1; right >= 1; right -= 2) {
		if (right === 6) right = 5;
		for (let vert = 0; vert < size; vert++) {
			for (let j = 0; j < 2; j++) {
				const x = right - j;
				const upward = ((right + 1) & 2) === 0;
				const y = upward ? size - 1 - vert : vert;
				if (fn[y][x] || bit >= rawCodewords * 8) continue;
				if (dark(x, y) !== masks[mask](x, y)) codewords[bit >>> 3] |= 1 << (7 - (bit & 7));
				bit++;
			}
		}
	}

	// De-interleave the data codewords of the blocks (short blocks first; the error correction codewords follow).
	const blocks = blockCount[level][version];
	const ecc = eccPerBlock[level][version];
	const shortBlocks = blocks - (rawCodewords % blocks);
	const shortData = Math.floor(rawCodewords / blocks) - ecc;
	const lengths = Array.from({ length: blocks }, (_, b) => shortData + (b >= shortBlocks ? 1 : 0));
	const parts = lengths.map(() => [] as number[]);
	let k = 0;
	for (let i = 0; i <= shortData; i++) {
		for (let b = 0; b < blocks; b++) if (i < lengths[b]) parts[b].push(codewords[k++]);
	}
	const dataBytes = parts.flat();

	// Segments.
	let pos = 0;
	const read = (n: number) => {
		let value = 0;
		for (let i = 0; i < n; i++, pos++) {
			if (pos >= dataBytes.length * 8) throw new Error('the data ends inside a segment');
			value = (value << 1) | ((dataBytes[pos >>> 3] >>> (7 - (pos & 7))) & 1);
		}
		return value;
	};
	const bytes: number[] = [];
	const alnum = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:';
	const ascii = (s: string) => bytes.push(...[...s].map((c) => c.charCodeAt(0)));
	while (dataBytes.length * 8 - pos >= 4) {
		const mode = read(4);
		if (mode === 0) break;
		if (mode === 0b0100) {
			const count = read(version <= 9 ? 8 : 16);
			for (let i = 0; i < count; i++) bytes.push(read(8));
		} else if (mode === 0b0001) {
			let count = read(version <= 9 ? 10 : 12);
			for (; count >= 3; count -= 3) ascii(String(read(10)).padStart(3, '0'));
			if (count === 2) ascii(String(read(7)).padStart(2, '0'));
			if (count === 1) ascii(String(read(4)));
		} else if (mode === 0b0010) {
			let count = read(version <= 9 ? 9 : 11);
			for (; count >= 2; count -= 2) {
				const v = read(11);
				ascii(alnum[Math.floor(v / 45)] + alnum[v % 45]);
			}
			if (count === 1) ascii(alnum[read(6)]);
		} else {
			throw new Error(`unsupported segment mode ${mode}`);
		}
	}
	const text = new TextDecoder('utf-8', { fatal: true }).decode(new Uint8Array(bytes));
	return { text, version, level, mask };
}

import { describe, expect, it } from 'vitest';
import { encodeWav, mixToMono, resample, speechSampleRate, toSpeechWav } from './wav.ts';

// The WAV the SPA uploads (spec 29 §5.1, SP-07).

async function header(blob: Blob) {
	const view = new DataView(await blob.arrayBuffer());
	const ascii = (offset: number, length: number) =>
		String.fromCharCode(...Array.from({ length }, (_, i) => view.getUint8(offset + i)));
	return {
		view,
		riff: ascii(0, 4),
		wave: ascii(8, 4),
		format: view.getUint16(20, true),
		channels: view.getUint16(22, true),
		rate: view.getUint32(24, true),
		bits: view.getUint16(34, true),
		data: ascii(36, 4),
		dataBytes: view.getUint32(40, true)
	};
}

describe('encodeWav', () => {
	it('writes 16-bit PCM mono at 16 kHz', async () => {
		const wav = encodeWav(new Float32Array([0, 0.5, -0.5, 1, -1]));
		expect(wav.type).toBe('audio/wav');
		const h = await header(wav);
		expect([h.riff, h.wave, h.data]).toEqual(['RIFF', 'WAVE', 'data']);
		expect([h.format, h.channels, h.rate, h.bits]).toEqual([1, 1, speechSampleRate, 16]);
		expect(h.dataBytes).toBe(10);
		expect(wav.size).toBe(54);
		const samples = [0, 1, 2, 3, 4].map((i) => h.view.getInt16(44 + i * 2, true));
		expect(samples).toEqual([0, 16383, -16384, 32767, -32768]);
	});

	it('clamps samples outside [-1, 1]', async () => {
		const h = await header(encodeWav(new Float32Array([2, -3])));
		expect([h.view.getInt16(44, true), h.view.getInt16(46, true)]).toEqual([32767, -32768]);
	});
});

describe('mixToMono', () => {
	it('averages the channels', () => {
		const mono = mixToMono([new Float32Array([1, 0, 0.5]), new Float32Array([0, 0, -0.5])]);
		expect(Array.from(mono)).toEqual([0.5, 0, 0]);
	});

	it('keeps a single channel and handles none', () => {
		const one = new Float32Array([0.25]);
		expect(mixToMono([one])).toBe(one);
		expect(mixToMono([]).length).toBe(0);
	});
});

describe('resample', () => {
	it('downsamples 48 kHz to 16 kHz by averaging', () => {
		const input = new Float32Array(48_000).map((_, i) => (i % 3 === 0 ? 0.3 : 0));
		const out = resample(input, 48_000, 16_000);
		expect(out.length).toBe(16_000);
		for (const sample of out.slice(0, 10)) expect(sample).toBeCloseTo(0.1, 5);
	});

	it('handles rates that are not multiples (44.1 kHz)', () => {
		const out = resample(new Float32Array(44_100).fill(0.5), 44_100, 16_000);
		expect(out.length).toBe(16_000);
		expect(out.every((s) => Math.abs(s - 0.5) < 1e-6)).toBe(true);
	});

	it('upsamples by linear interpolation', () => {
		const out = resample(new Float32Array([0, 1]), 8_000, 16_000);
		expect(Array.from(out)).toEqual([0, 0.5, 1, 1]);
	});

	it('returns the input when the rate already fits', () => {
		const input = new Float32Array([0.1]);
		expect(resample(input, 16_000, 16_000)).toBe(input);
	});
});

describe('toSpeechWav', () => {
	it('mixes, resamples and encodes decoded audio', async () => {
		const left = new Float32Array(4_800).fill(0.5);
		const right = new Float32Array(4_800).fill(-0.5);
		const wav = toSpeechWav({
			sampleRate: 48_000,
			numberOfChannels: 2,
			getChannelData: (i) => (i === 0 ? left : right)
		});
		const h = await header(wav);
		expect(h.rate).toBe(16_000);
		expect(h.dataBytes).toBe(1_600 * 2);
		expect(h.view.getInt16(44, true)).toBe(0);
	});
});

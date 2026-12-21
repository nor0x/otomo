// The audio format of spec 28 §5.1: WAV, PCM 16-bit little-endian, mono, 16,000 Hz.

export const speechSampleRate = 16_000;

/** Averages the channels of an audio buffer into one. */
export function mixToMono(channels: readonly Float32Array[]): Float32Array {
	const first = channels[0];
	if (!first) return new Float32Array(0);
	if (channels.length === 1) return first;
	const mono = new Float32Array(first.length);
	for (const channel of channels) {
		for (let i = 0; i < mono.length; i++) mono[i] += (channel[i] ?? 0) / channels.length;
	}
	return mono;
}

/**
 * Resamples by averaging the input samples that fall into each output sample (a box filter, enough against aliasing
 * for speech when downsampling) or by linear interpolation when upsampling.
 */
export function resample(samples: Float32Array, fromRate: number, toRate: number): Float32Array {
	if (fromRate === toRate || samples.length === 0) return samples;
	const ratio = fromRate / toRate;
	const length = Math.max(1, Math.floor(samples.length / ratio));
	const out = new Float32Array(length);
	for (let i = 0; i < length; i++) {
		const start = i * ratio;
		if (ratio > 1) {
			const from = Math.floor(start);
			const to = Math.min(samples.length, Math.floor(start + ratio));
			let sum = 0;
			for (let j = from; j < to; j++) sum += samples[j];
			out[i] = to > from ? sum / (to - from) : samples[from];
		} else {
			const j = Math.floor(start);
			const t = start - j;
			out[i] = (samples[j] ?? 0) * (1 - t) + (samples[j + 1] ?? samples[j] ?? 0) * t;
		}
	}
	return out;
}

/** A WAV file of 16-bit PCM mono samples at `sampleRate`; samples are clamped to [-1, 1]. */
export function encodeWav(samples: Float32Array, sampleRate = speechSampleRate): Blob {
	const data = samples.length * 2;
	const buffer = new ArrayBuffer(44 + data);
	const view = new DataView(buffer);
	const ascii = (offset: number, text: string) => {
		for (let i = 0; i < text.length; i++) view.setUint8(offset + i, text.charCodeAt(i));
	};
	ascii(0, 'RIFF');
	view.setUint32(4, 36 + data, true);
	ascii(8, 'WAVE');
	ascii(12, 'fmt ');
	view.setUint32(16, 16, true);
	view.setUint16(20, 1, true); // PCM
	view.setUint16(22, 1, true); // mono
	view.setUint32(24, sampleRate, true);
	view.setUint32(28, sampleRate * 2, true);
	view.setUint16(32, 2, true);
	view.setUint16(34, 16, true);
	ascii(36, 'data');
	view.setUint32(40, data, true);
	for (let i = 0; i < samples.length; i++) {
		const s = Math.max(-1, Math.min(1, samples[i]));
		view.setInt16(44 + i * 2, s < 0 ? s * 0x8000 : s * 0x7fff, true);
	}
	return new Blob([buffer], { type: 'audio/wav' });
}

/** Decoded audio as the WAV of spec 28 §5.1. */
export function toSpeechWav(audio: {
	sampleRate: number;
	numberOfChannels: number;
	getChannelData(channel: number): Float32Array;
}): Blob {
	const channels = Array.from({ length: audio.numberOfChannels }, (_, i) =>
		audio.getChannelData(i)
	);
	return encodeWav(resample(mixToMono(channels), audio.sampleRate, speechSampleRate));
}

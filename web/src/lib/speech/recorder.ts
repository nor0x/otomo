import { toSpeechWav } from './wav.ts';

// Recording for voice input (spec 29 §6.5): MediaRecorder in whatever container the browser picks, decoded with the
// Web Audio API and turned into the WAV of spec 29 §5.1 when the user stops. Nothing is kept or uploaded before that.

/** Whether this page can record: a secure context with `getUserMedia` and `MediaRecorder`. */
export type RecordingSupport = 'ok' | 'insecure' | 'unsupported';

export function recordingSupport(): RecordingSupport {
	if (typeof window === 'undefined') return 'unsupported';
	if (!window.isSecureContext) return 'insecure';
	if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === 'undefined')
		return 'unsupported';
	return 'ok';
}

/** Why recording could not start or finish. */
export type RecorderFailureReason = 'denied' | 'noDevice' | 'unsupported' | 'failed';

export class RecorderFailure extends Error {
	constructor(
		readonly reason: RecorderFailureReason,
		message?: string
	) {
		super(message ?? reason);
		this.name = 'RecorderFailure';
	}
}

/** A running recording. */
export interface Recording {
	/** The input level now, 0–1, for the button's meter. */
	level(): number;
	/** Stops and returns the WAV; the microphone is released at once. */
	stop(): Promise<Blob>;
	/** Stops and throws the recording away. */
	cancel(): void;
}

export type StartRecording = () => Promise<Recording>;

/** Where the composer's microphone button is (spec 29 §6.6). */
export type DictationState = 'idle' | 'starting' | 'recording' | 'transcribing';

function failureOf(error: unknown): RecorderFailure {
	const name = error instanceof DOMException ? error.name : '';
	if (name === 'NotAllowedError' || name === 'SecurityError') return new RecorderFailure('denied');
	if (name === 'NotFoundError' || name === 'OverconstrainedError')
		return new RecorderFailure('noDevice');
	if (name === 'NotSupportedError') return new RecorderFailure('unsupported');
	return new RecorderFailure('failed', error instanceof Error ? error.message : undefined);
}

export const startRecording: StartRecording = async () => {
	if (recordingSupport() !== 'ok') throw new RecorderFailure('unsupported');
	let stream: MediaStream;
	try {
		stream = await navigator.mediaDevices.getUserMedia({
			audio: {
				channelCount: 1,
				echoCancellation: true,
				noiseSuppression: true,
				autoGainControl: true
			}
		});
	} catch (error) {
		throw failureOf(error);
	}
	const release = () => stream.getTracks().forEach((track) => track.stop());
	let context: AudioContext;
	let recorder: MediaRecorder;
	try {
		context = new AudioContext();
		recorder = new MediaRecorder(stream);
	} catch (error) {
		release();
		throw failureOf(error);
	}
	const analyser = context.createAnalyser();
	analyser.fftSize = 512;
	context.createMediaStreamSource(stream).connect(analyser);
	const samples = new Float32Array(analyser.fftSize);
	const chunks: Blob[] = [];
	recorder.ondataavailable = (event) => {
		if (event.data.size > 0) chunks.push(event.data);
	};
	const stopped = new Promise<void>((resolve) => (recorder.onstop = () => resolve()));
	recorder.start(250);

	const finish = () => {
		if (recorder.state !== 'inactive') recorder.stop();
		release();
	};

	return {
		level() {
			analyser.getFloatTimeDomainData(samples);
			let sum = 0;
			for (const s of samples) sum += s * s;
			// RMS of speech is mostly below 0.3; scale it so normal speech fills the meter.
			return Math.min(1, Math.sqrt(sum / samples.length) * 4);
		},
		async stop() {
			finish();
			await stopped;
			try {
				const encoded = await new Blob(chunks, { type: recorder.mimeType }).arrayBuffer();
				const decoded = await context.decodeAudioData(encoded);
				return toSpeechWav(decoded);
			} catch (error) {
				throw failureOf(error);
			} finally {
				void context.close();
			}
		},
		cancel() {
			finish();
			chunks.length = 0;
			void context.close();
		}
	};
};

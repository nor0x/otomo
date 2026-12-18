import { uploadFileWithProgress, type Schemas, type UploadJob } from '#lib/api/client.ts';
import { ApiError } from '#lib/api/errors.ts';

type FileDto = Schemas['FileDto'];

export interface Attachment {
	key: string;
	name: string;
	sizeBytes: number;
	mimeType: string;
	status: 'uploading' | 'done' | 'error';
	/** 0–1; null while the size of the work is unknown (native pickers upload themselves). */
	progress: number | null;
	file: FileDto | null;
	error: string | null;
}

export type Uploader = (file: File, onProgress: (fraction: number) => void) => UploadJob;

let counter = 0;

/** Files attached to the next message: uploads start right away; sending waits until all are done. */
export class AttachmentQueue {
	items = $state<Attachment[]>([]);
	readonly uploading = $derived(this.items.some((i) => i.status === 'uploading'));
	readonly fileIds = $derived(this.items.flatMap((i) => (i.file ? [i.file.id] : [])));

	readonly #upload: Uploader;
	/* eslint-disable-next-line svelte/prefer-svelte-reactivity -- upload handles, not rendered */
	readonly #jobs = new Map<string, UploadJob>();

	constructor(upload: Uploader = (file, onProgress) => uploadFileWithProgress(file, onProgress)) {
		this.#upload = upload;
	}

	/** Uploads files (drop, paste) with progress. */
	add(files: File[]): void {
		for (const file of files) {
			const key = `a${++counter}`;
			this.items.push({
				key,
				name: file.name || 'pasted-file',
				sizeBytes: file.size,
				mimeType: file.type || 'application/octet-stream',
				status: 'uploading',
				progress: 0,
				file: null,
				error: null
			});
			const job = this.#upload(file, (fraction) => this.#update(key, { progress: fraction }));
			this.#jobs.set(key, job);
			job.done.then(
				(dto) => {
					this.#jobs.delete(key);
					this.#update(key, { status: 'done', progress: 1, file: dto });
				},
				(error: unknown) => {
					this.#jobs.delete(key);
					this.#update(key, {
						status: 'error',
						error: error instanceof ApiError ? error.title : String(error)
					});
				}
			);
		}
	}

	/** Tracks an upload done elsewhere (the native picker); its files are added when it finishes. */
	track(pending: Promise<FileDto[]>, label: string): void {
		const key = `a${++counter}`;
		this.items.push({
			key,
			name: label,
			sizeBytes: 0,
			mimeType: '',
			status: 'uploading',
			progress: null,
			file: null,
			error: null
		});
		pending.then(
			(files) => {
				const index = this.items.findIndex((i) => i.key === key);
				if (index < 0) return; // removed meanwhile
				const done = files.map<Attachment>((file) => ({
					key: `a${++counter}`,
					name: file.fileName,
					sizeBytes: file.sizeBytes,
					mimeType: file.mimeType,
					status: 'done',
					progress: 1,
					file,
					error: null
				}));
				this.items.splice(index, 1, ...done);
			},
			(error: unknown) =>
				this.#update(key, {
					status: 'error',
					error: error instanceof ApiError ? error.title : String(error)
				})
		);
	}

	remove(key: string): void {
		this.#jobs.get(key)?.abort();
		this.items = this.items.filter((i) => i.key !== key);
	}

	clear(): void {
		this.items = [];
	}

	#update(key: string, patch: Partial<Attachment>): void {
		const item = this.items.find((i) => i.key === key);
		if (item) Object.assign(item, patch);
	}
}

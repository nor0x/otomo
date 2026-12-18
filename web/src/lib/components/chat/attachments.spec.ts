import { describe, expect, it } from 'vitest';
import type { Schemas } from '#lib/api/client.ts';
import { toApiError } from '#lib/api/errors.ts';
import { AttachmentQueue } from './attachments.svelte.ts';

type FileDto = Schemas['FileDto'];

function dto(id: string, name: string): FileDto {
	return {
		id,
		fileName: name,
		mimeType: 'text/plain',
		sizeBytes: 3,
		origin: 'ChatUpload',
		createdAt: ''
	};
}

function controlledUploader() {
	const uploads: {
		file: File;
		progress: (f: number) => void;
		resolve: (d: FileDto) => void;
		reject: (e: unknown) => void;
		aborted: boolean;
	}[] = [];
	const upload = (file: File, progress: (f: number) => void) => {
		let resolve!: (d: FileDto) => void;
		let reject!: (e: unknown) => void;
		const done = new Promise<FileDto>((res, rej) => {
			resolve = res;
			reject = rej;
		});
		const entry = { file, progress, resolve, reject, aborted: false };
		uploads.push(entry);
		return {
			done,
			abort: () => {
				entry.aborted = true;
				reject(toApiError(0, { errorCode: 'aborted', title: 'Upload cancelled' }));
			}
		};
	};
	return { uploads, upload };
}

const tick = () => new Promise((r) => setTimeout(r, 0));

describe('AttachmentQueue', () => {
	it('tracks progress, completion and errors, and lists only finished file IDs', async () => {
		const { uploads, upload } = controlledUploader();
		const queue = new AttachmentQueue(upload);
		queue.add([new File(['abc'], 'a.txt', { type: 'text/plain' }), new File(['x'], 'b.png')]);

		expect(queue.items.map((i) => [i.name, i.status, i.progress])).toEqual([
			['a.txt', 'uploading', 0],
			['b.png', 'uploading', 0]
		]);
		expect(queue.uploading).toBe(true);

		uploads[0].progress(0.5);
		expect(queue.items[0].progress).toBe(0.5);

		uploads[0].resolve(dto('f1', 'a.txt'));
		uploads[1].reject(toApiError(413, { title: 'File too large' }));
		await tick();

		expect(queue.items[0]).toMatchObject({ status: 'done', progress: 1 });
		expect(queue.items[1]).toMatchObject({ status: 'error', error: 'File too large' });
		expect(queue.uploading).toBe(false);
		expect(queue.fileIds).toEqual(['f1']);
	});

	it('aborts an upload that is removed', async () => {
		const { uploads, upload } = controlledUploader();
		const queue = new AttachmentQueue(upload);
		queue.add([new File(['abc'], 'a.txt')]);
		queue.remove(queue.items[0].key);
		await tick();
		expect(uploads[0].aborted).toBe(true);
		expect(queue.items).toEqual([]);
	});

	it('replaces a tracked native upload with its files', async () => {
		const queue = new AttachmentQueue(controlledUploader().upload);
		let finish!: (files: FileDto[]) => void;
		queue.track(new Promise((r) => (finish = r)), 'Uploading…');
		expect(queue.items[0]).toMatchObject({ status: 'uploading', progress: null });
		finish([dto('f1', 'a.txt'), dto('f2', 'b.txt')]);
		await tick();
		expect(queue.items.map((i) => i.name)).toEqual(['a.txt', 'b.txt']);
		expect(queue.fileIds).toEqual(['f1', 'f2']);
	});
});

import type { ArtifactFile } from '#lib/api/artifacts.ts';

// Helpers for showing the files of an artifact version (spec 14 §7): languages, code fences, the file tree and
// paths relative to a file. All of them treat file names and contents as untrusted text.

/** File extensions whose name is not a Shiki language id. */
const languages: Record<string, string> = {
	cjs: 'javascript',
	mjs: 'javascript',
	cts: 'typescript',
	mts: 'typescript',
	htm: 'html',
	yml: 'yaml',
	sh: 'bash',
	txt: 'text',
	lock: 'text',
	env: 'text',
	gitignore: 'text'
};

/** The Shiki language of a path, from its extension (`dockerfile` and `makefile` by name). */
export function languageOf(path: string): string {
	const name = (path.split('/').pop() ?? '').toLowerCase();
	if (name === 'dockerfile' || name === 'makefile') return name;
	const dot = name.lastIndexOf('.');
	if (dot < 0) return 'text';
	const ext = name.slice(dot + 1);
	return languages[ext] ?? ext;
}

/** A markdown code fence around `code` that `code` itself cannot close. */
export function fence(code: string, language: string): string {
	const longest = Math.max(2, ...[...code.matchAll(/`+/g)].map((m) => m[0].length));
	const marks = '`'.repeat(longest + 1);
	const lang = /^[\w+#.-]+$/.test(language) ? language : 'text';
	return `${marks}${lang}\n${code}${code.endsWith('\n') ? '' : '\n'}${marks}\n`;
}

export interface FileTreeNode {
	name: string;
	/** Full path for files; the folder's path for folders. */
	path: string;
	file?: ArtifactFile;
	children: FileTreeNode[];
}

/** The files as a tree, folders first, then by name. */
export function fileTree(files: ArtifactFile[]): FileTreeNode[] {
	const root: FileTreeNode = { name: '', path: '', children: [] };
	for (const file of files) {
		const parts = file.path.split('/').filter(Boolean);
		let node = root;
		parts.forEach((part, index) => {
			const path = parts.slice(0, index + 1).join('/');
			if (index === parts.length - 1) {
				node.children.push({ name: part, path, file, children: [] });
				return;
			}
			let folder = node.children.find((c) => !c.file && c.name === part);
			if (!folder) {
				folder = { name: part, path, children: [] };
				node.children.push(folder);
			}
			node = folder;
		});
	}
	const sort = (nodes: FileTreeNode[]) => {
		nodes.sort((a, b) => (!a.file === !b.file ? a.name.localeCompare(b.name) : a.file ? 1 : -1));
		for (const n of nodes) sort(n.children);
	};
	sort(root.children);
	return root.children;
}

/**
 * A relative reference (`data/sales.csv`, `../x.json`) resolved against the folder of `from`, or null when it is not
 * a plain relative path inside the version (a URL, an absolute path, a protocol-relative path, or one that climbs out).
 */
export function resolveRelative(from: string, reference: string): string | null {
	const ref = reference.trim();
	if (!ref || /^[a-z][a-z\d+.-]*:/i.test(ref) || ref.startsWith('/') || ref.startsWith('\\'))
		return null;
	const clean = ref.split(/[?#]/)[0];
	const parts = from.split('/').slice(0, -1);
	for (const part of clean.split('/')) {
		if (part === '' || part === '.') continue;
		if (part === '..') {
			if (!parts.length) return null;
			parts.pop();
		} else parts.push(part);
	}
	return parts.length ? parts.join('/') : null;
}

/** The entry file of a version (its `entryPath`), else the first file. */
export function entryFile(files: ArtifactFile[], entryPath: string): ArtifactFile | undefined {
	return files.find((f) => f.path === entryPath) ?? files[0];
}

/** MIME types shown as text (Custom kind). */
export function isTextMime(mimeType: string): boolean {
	const type = mimeType.split(';')[0].trim().toLowerCase();
	return (
		type.startsWith('text/') ||
		type === 'application/json' ||
		type.endsWith('+json') ||
		type === 'application/x-yaml' ||
		type === 'application/yaml' ||
		type === 'application/javascript' ||
		type === 'application/toml'
	);
}

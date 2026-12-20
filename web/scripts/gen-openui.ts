// Generates the OpenUI library spec and the "Interactive UI" prompt section from web/src/lib/openui/library
// (spec 27 §5.2, D76). `--check` fails when the checked-in files differ from what it would write.
// Usage: node scripts/gen-openui.ts [--check]
process.env.OPENUI_TELEMETRY_DISABLED = '1';
process.env.DO_NOT_TRACK = '1';

import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const { buildLibrarySpec, buildPrompt, buildReference, referenceMarkers } =
	await import('../src/lib/openui/library/build.ts');
const { compatibilityProblems } = await import('../src/lib/openui/library/compat.ts');
type LibrarySpecFile = import('../src/lib/openui/library/compat.ts').LibrarySpecFile;

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const specPath = join(root, 'src', 'Otomo.OpenUi', 'Library', 'otomo.spec.json');
const promptPath = join(root, 'src', 'Otomo.Runtime', 'Prompts', 'openui.md');
const guidePath = join(root, 'docs', 'guides', 'generative-ui.md');
const check = process.argv.includes('--check');

const spec = buildLibrarySpec();
const outputs: [string, string][] = [
	[specPath, JSON.stringify(spec, null, '\t') + '\n'],
	[promptPath, buildPrompt(spec)],
	[guidePath, withReference(readFileSync(guidePath, 'utf8'), buildReference(spec))]
];

/** The guide with its library reference between the markers replaced. */
function withReference(guide: string, reference: string): string {
	const [begin, end] = referenceMarkers;
	const from = guide.indexOf(begin);
	const to = guide.indexOf(end);
	if (from < 0 || to < from) {
		console.error(`gen:openui: ${relative(root, guidePath)} needs the library reference markers`);
		process.exit(1);
	}
	return `${guide.slice(0, from + begin.length)}\n\n${reference}\n${guide.slice(to)}`;
}

if (existsSync(specPath)) {
	const previous = JSON.parse(readFileSync(specPath, 'utf8')) as LibrarySpecFile;
	const problems = compatibilityProblems(previous, spec);
	if (problems.length) {
		console.error(
			`gen:openui: incompatible change to library ${spec.id} version ${spec.version} (raise LIBRARY_VERSION, D75):\n- ` +
				problems.join('\n- ')
		);
		process.exit(1);
	}
}

let stale = 0;
for (const [path, text] of outputs) {
	const current = existsSync(path) ? readFileSync(path, 'utf8') : null;
	if (current === text) continue;
	if (check) {
		console.error(
			`gen:openui: ${relative(root, path)} is out of date; run npm --prefix web run gen:openui`
		);
		stale++;
		continue;
	}
	mkdirSync(dirname(path), { recursive: true });
	writeFileSync(path, text);
	console.log(`gen:openui: wrote ${relative(root, path)}`);
}
if (stale) process.exit(1);

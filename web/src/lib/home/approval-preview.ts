import type { ResolvedDesign } from '#lib/api/home.ts';
import type { PackImportPreview } from '#lib/api/home-packs.ts';
import type { ApprovalPreview } from '#lib/api/inputs.ts';

/** The approval preview kind of the home tools (spec 26 §6.10). */
export const homeDesignPreviewKind = 'homeDesign';

/** One side of a design change: the design's reference and the design as resolved (null: deleted or not valid). */
export interface DesignSide {
	ref: string | null;
	design: ResolvedDesign | null;
}

/** A file the call changes: its text before and after (null: it does not exist on that side). */
export interface ChangedFile {
	path: string;
	before: string | null;
	after: string | null;
}

export type HomeDesignPreview =
	| { kind: 'design'; before: DesignSide; after: DesignSide; files: ChangedFile[] }
	| { kind: 'install'; installed: string | null; pack: PackImportPreview }
	| { kind: 'error'; message: string };

function record(value: unknown): Record<string, unknown> {
	return value !== null && typeof value === 'object' && !Array.isArray(value)
		? (value as Record<string, unknown>)
		: {};
}

function text(value: unknown): string | null {
	return typeof value === 'string' ? value : null;
}

function side(value: Record<string, unknown>): DesignSide {
	const design = record(value.design);
	return {
		ref: text(value.ref),
		design: 'layout' in design ? (design as unknown as ResolvedDesign) : null
	};
}

/**
 * Reads a homeDesign approval preview: a write or `set_home_design` (the design before and after, and for writes the
 * files' texts), or an `install_home_pack` (the import dry run, or why it cannot be installed).
 */
export function parseHomeDesignPreview(preview: ApprovalPreview): HomeDesignPreview {
	const before = record(preview.before);
	const after = record(preview.after);
	if (typeof after.error === 'string') return { kind: 'error', message: after.error };
	if ('import' in after) {
		return {
			kind: 'install',
			installed: text(before.installed),
			pack: after.import as PackImportPreview
		};
	}
	const old = record(before.files);
	const now = record(after.files);
	const files = [...new Set([...Object.keys(old), ...Object.keys(now)])]
		.sort()
		.map((path) => ({ path, before: text(old[path]), after: text(now[path]) }))
		.filter((file) => file.before !== file.after);
	return { kind: 'design', before: side(before), after: side(after), files };
}

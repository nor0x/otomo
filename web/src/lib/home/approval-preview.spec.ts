import { describe, expect, it } from 'vitest';
import { parseHomeDesignPreview } from './approval-preview.ts';

const design = { ref: 'local/local#wall', title: 'Wall', layout: { kind: 'grid', blocks: [] } };

describe('parseHomeDesignPreview', () => {
	it('reads a write: both designs and the files that change', () => {
		const parsed = parseHomeDesignPreview({
			kind: 'homeDesign',
			before: {
				ref: 'local/local#wall',
				design,
				files: { 'designs/wall.json': 'a', 'themes/x.json': 'same' }
			},
			after: {
				ref: 'local/local#wall',
				design: null,
				files: { 'designs/wall.json': 'b', 'themes/x.json': 'same', 'assets/new.png': '(binary)' }
			}
		});
		expect(parsed.kind).toBe('design');
		if (parsed.kind !== 'design') return;
		expect(parsed.before.design?.title).toBe('Wall');
		expect(parsed.after.design).toBeNull();
		expect(parsed.files).toEqual([
			{ path: 'assets/new.png', before: null, after: '(binary)' },
			{ path: 'designs/wall.json', before: 'a', after: 'b' }
		]);
	});

	it('reads set_home_design without files', () => {
		const parsed = parseHomeDesignPreview({
			kind: 'homeDesign',
			before: { ref: 'otomo/otomo#room', design },
			after: { ref: 'local/local#wall', design }
		});
		expect(parsed).toMatchObject({ kind: 'design', files: [], after: { ref: 'local/local#wall' } });
	});

	it('reads an install and its error', () => {
		const pack = { key: 'ana/aurora', version: '1.0.0' };
		expect(
			parseHomeDesignPreview({
				kind: 'homeDesign',
				before: { installed: '0.9.0' },
				after: { import: pack }
			})
		).toEqual({ kind: 'install', installed: '0.9.0', pack });
		expect(
			parseHomeDesignPreview({ kind: 'homeDesign', before: {}, after: { error: 'Not a pack.' } })
		).toEqual({ kind: 'error', message: 'Not a pack.' });
	});
});

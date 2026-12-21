import { describe, expect, it } from 'vitest';
import {
	diffLines,
	isValidSlug,
	issuesFor,
	renderInstructions,
	sectionOf,
	toggleTool,
	variableNames,
	visibleSections,
	withSandboxTools,
	type Features
} from './agents.ts';

const features = (overrides: Partial<Features> = {}): Features => ({
	sandbox: 'disabled',
	browser: 'disabled',
	knowledge: 'unavailable',
	skills: 'unavailable',
	mcp: 'unavailable',
	outputTypes: 'unavailable',
	externalCli: 'unavailable',
	approvals: 'unavailable',
	delegation: 'unavailable',
	...overrides
});

describe('visibleSections', () => {
	it('shows only sections whose feature is available', () => {
		expect(visibleSections(features())).toEqual([
			'general',
			'instructions',
			'model',
			'tools',
			'limits',
			'jobs',
			'history'
		]);
		expect(visibleSections(features({ sandbox: 'available', mcp: 'available' }))).toEqual([
			'general',
			'instructions',
			'model',
			'tools',
			'mcp',
			'sandbox',
			'limits',
			'jobs',
			'history'
		]);
	});

	it('hides feature sections when meta is not loaded', () => {
		expect(visibleSections(null)).not.toContain('sandbox');
	});
});

describe('sectionOf', () => {
	it.each([
		['instructions', 'instructions'],
		['variables.bad name', 'instructions'],
		['model.fallbacks[1]', 'model'],
		['approval.autoApproverModel', 'tools'],
		['tools.enabledBuiltins[0]', 'tools'],
		['skillIds[2]', 'skills'],
		['mcpServers[0].serverId', 'mcp'],
		['browser.mode', 'sandbox'],
		['workspaceControl.enabled', 'delegation'],
		['context.compactAtPercent', 'limits'],
		['name', 'general']
	])('%s → %s', (field, section) => {
		expect(sectionOf(field)).toBe(section);
	});
});

describe('issuesFor', () => {
	it('matches the field and everything below it, but not siblings with a shared prefix', () => {
		const issues = [
			{ field: 'model', code: 'a', message: '' },
			{ field: 'model.primary', code: 'b', message: '' },
			{ field: 'model.fallbacks[0]', code: 'c', message: '' },
			{ field: 'modelX', code: 'd', message: '' }
		];
		expect(issuesFor(issues, 'model').map((i) => i.code)).toEqual(['a', 'b', 'c']);
		expect(issuesFor(issues, 'model.fallbacks').map((i) => i.code)).toEqual(['c']);
	});
});

describe('instructions', () => {
	it('lists built-in variables before the agent’s own', () => {
		expect(variableNames({ company: 'ACME' })).toEqual(['date', 'agent.name', 'company']);
	});

	it('fills known variables and leaves unknown placeholders alone', () => {
		const text = renderInstructions(
			'Hi {{ company }} from {{agent.name}} on {{date}}; {{missing}}',
			{ company: 'ACME' },
			'Researcher',
			new Date('2026-03-04T10:00:00Z')
		);
		expect(text).toBe('Hi ACME from Researcher on 2026-03-04; {{missing}}');
	});

	it('lets built-ins win over variables with the same name', () => {
		expect(
			renderInstructions('{{date}}', { date: 'x' }, 'A', new Date('2026-01-02T00:00:00Z'))
		).toBe('2026-01-02');
	});
});

describe('slugs', () => {
	it('validates slugs', () => {
		expect(isValidSlug('ok-slug-2')).toBe(true);
		expect(isValidSlug('a')).toBe(false);
		expect(isValidSlug('Has Caps')).toBe(false);
	});
});

describe('toggleTool', () => {
	it('keeps catalog order and unknown names', () => {
		expect(toggleTool(['shell', 'custom'], 'web_fetch', true)).toEqual([
			'web_fetch',
			'shell',
			'custom'
		]);
		expect(toggleTool(['web_fetch', 'shell'], 'web_fetch', false)).toEqual(['shell']);
		expect(toggleTool(['shell'], 'shell', true)).toEqual(['shell']);
	});
});

describe('withSandboxTools', () => {
	it('adds the shell and file tools in catalog order and keeps the rest', () => {
		expect(withSandboxTools(['ask_user', 'web_fetch', 'custom'])).toEqual([
			'ask_user',
			'web_fetch',
			'read_file',
			'write_file',
			'edit_file',
			'list_files',
			'search_files',
			'shell',
			'custom'
		]);
	});

	it('changes nothing when they are already on', () => {
		const all = withSandboxTools(['ask_user']);
		expect(withSandboxTools(all)).toEqual(all);
	});
});

describe('diffLines', () => {
	it('marks unchanged, changed, removed and added lines', () => {
		const rows = diffLines('a\nb\nc\nd', 'a\nB\nc\ne\nf');
		expect(rows).toEqual([
			{ kind: 'same', left: 'a', right: 'a' },
			{ kind: 'changed', left: 'b', right: 'B' },
			{ kind: 'same', left: 'c', right: 'c' },
			{ kind: 'changed', left: 'd', right: 'e' },
			{ kind: 'added', left: null, right: 'f' }
		]);
	});

	it('handles removals and identical texts', () => {
		expect(diffLines('a\nb', 'a').map((r) => r.kind)).toEqual(['same', 'removed']);
		expect(diffLines('x', 'x')).toEqual([{ kind: 'same', left: 'x', right: 'x' }]);
	});
});

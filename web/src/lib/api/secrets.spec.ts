import { describe, expect, it } from 'vitest';
import { usageHref } from './secrets.ts';

describe('usageHref', () => {
	it('links an agent usage to the section that has the reference (spec 32 §7)', () => {
		expect(usageHref({ kind: 'agent', id: 'a1', name: 'Coder', section: 'sandbox' })).toBe(
			'/agents/a1/settings/sandbox'
		);
		expect(usageHref({ kind: 'agent', id: 'a1', name: 'Coder', section: 'harness' })).toBe(
			'/agents/a1/settings/harness'
		);
		expect(usageHref({ kind: 'agent', id: 'a1', name: 'Coder' })).toBe('/agents/a1/settings');
		expect(usageHref({ kind: 'mcpServer', id: 'm1', name: 'remote' })).toBe('/settings/mcp');
	});
});

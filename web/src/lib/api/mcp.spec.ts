import { describe, expect, it } from 'vitest';
import {
	emptyMcpForm,
	mcpClientConfig,
	mcpFormFromServer,
	mcpFormProblems,
	mcpRequestFromForm,
	toolHints,
	type McpServer,
	type McpTool
} from './mcp.ts';

const server: McpServer = {
	id: 's1',
	name: 'files',
	transport: 'Stdio',
	command: 'npx',
	args: ['-y', 'server-files'],
	env: { ROOT: '/workspace' },
	secretEnv: [{ name: 'API_KEY', secretId: 'x', secretName: 'MCP_FILES_API_KEY', hint: '…1234' }],
	url: null,
	headers: {},
	secretHeaders: [],
	auth: 'None',
	hasBearerToken: false,
	oAuthConnected: false,
	defaultApproval: 'Inherit',
	enabled: true,
	toolCount: 2,
	toolCacheUpdatedAt: null,
	status: 'connected',
	lastError: null,
	usedBy: []
};

describe('MCP server form', () => {
	it('round-trips a stdio server and keeps stored secrets unless a new value is typed', () => {
		const form = mcpFormFromServer(server);
		expect(form.args).toBe('-y\nserver-files');
		expect(form.secretEnv).toEqual([{ key: 'API_KEY', value: '', existing: true, hint: '…1234' }]);
		const request = mcpRequestFromForm(form);
		expect(request).toMatchObject({
			name: 'files',
			transport: 'Stdio',
			command: 'npx',
			args: ['-y', 'server-files'],
			env: { ROOT: '/workspace' },
			secretEnv: { API_KEY: {} }
		});
		expect(request.url).toBeUndefined();

		form.secretEnv[0].value = 'new-secret';
		form.secretEnv.push({ key: ' ', value: 'ignored', existing: false });
		expect(mcpRequestFromForm(form).secretEnv).toEqual({ API_KEY: { value: 'new-secret' } });

		form.secretEnv = [];
		expect(mcpRequestFromForm(form).secretEnv).toEqual({});
	});

	it('sends the bearer token only when one was typed', () => {
		const form = {
			...emptyMcpForm(),
			name: 'remote',
			url: 'https://mcp.example.com/mcp',
			auth: 'Bearer' as const,
			hasBearerToken: true
		};
		expect(mcpRequestFromForm(form).bearerToken).toBeNull();
		expect(mcpFormProblems(form)).toEqual({});
		form.bearerToken = 'tok';
		expect(mcpRequestFromForm(form).bearerToken).toEqual({ value: 'tok' });
		expect(mcpRequestFromForm(form).command).toBeUndefined();
	});

	it('reports missing fields before saving', () => {
		expect(mcpFormProblems({ ...emptyMcpForm(), name: 'bad name', url: 'ftp://x' })).toEqual({
			name: 'mcp.form.nameInvalid',
			url: 'mcp.form.urlInvalid'
		});
		expect(
			mcpFormProblems({ ...emptyMcpForm(), name: 'ok', transport: 'Stdio', command: ' ' })
		).toEqual({ command: 'mcp.form.commandRequired' });
		expect(
			mcpFormProblems({ ...emptyMcpForm(), name: 'ok', url: 'https://x', auth: 'Bearer' })
		).toEqual({ bearerToken: 'mcp.form.tokenRequired' });
	});
});

describe('MCP helpers', () => {
	it('lists the hints a tool set', () => {
		const tool = {
			annotations: { readOnlyHint: true, destructiveHint: false, openWorldHint: true, title: 'x' }
		} as unknown as McpTool;
		expect(toolHints(tool)).toEqual(['readOnly', 'openWorld']);
		expect(toolHints({ annotations: null } as unknown as McpTool)).toEqual([]);
	});

	it('builds a client config with the /mcp URL and a token placeholder', () => {
		const config = JSON.parse(mcpClientConfig('https://otomo.example.com/')) as {
			mcpServers: Record<string, unknown>;
		};
		expect(config.mcpServers.otomo).toEqual({
			type: 'http',
			url: 'https://otomo.example.com/mcp',
			headers: { Authorization: 'Bearer <device token>' }
		});
	});
});

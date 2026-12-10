import { describe, expect, it } from 'vitest';
import { readApiError, toApiError } from './errors';

describe('toApiError', () => {
	it('reads Problem Details with errorCode and field errors', () => {
		const error = toApiError(400, {
			title: 'Validation failed',
			detail: 'Name is required',
			errorCode: 'validation_failed',
			errors: { name: ['Required'] }
		});
		expect(error.status).toBe(400);
		expect(error.errorCode).toBe('validation_failed');
		expect(error.title).toBe('Validation failed');
		expect(error.message).toBe('Name is required');
		expect(error.errors).toEqual({ name: ['Required'] });
	});

	it('falls back to a code derived from the status', () => {
		expect(toApiError(412, { title: 'Precondition Failed' }).errorCode).toBe(
			'concurrency_conflict'
		);
		expect(toApiError(418, {}).errorCode).toBe('http_error');
	});

	it('handles non-JSON bodies and network failures', () => {
		const text = toApiError(502, 'Bad gateway from proxy', 'Bad Gateway');
		expect(text.title).toBe('Bad Gateway');
		expect(text.detail).toBe('Bad gateway from proxy');
		expect(toApiError(0, undefined).errorCode).toBe('network_error');
	});
});

describe('readApiError', () => {
	it('parses a JSON problem response', async () => {
		const response = new Response(JSON.stringify({ title: 'Nope', errorCode: 'agent_not_found' }), {
			status: 404,
			headers: { 'content-type': 'application/problem+json' }
		});
		const error = await readApiError(response);
		expect(error.errorCode).toBe('agent_not_found');
	});

	it('keeps plain text bodies', async () => {
		const error = await readApiError(new Response('oops', { status: 500 }));
		expect(error.detail).toBe('oops');
		expect(error.errorCode).toBe('http_error');
	});
});

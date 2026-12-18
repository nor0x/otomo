/** An error returned by the otomo API as RFC 9457 Problem Details (spec 03 §5.2). */
export class ApiError extends Error {
	readonly status: number;
	readonly errorCode: string;
	readonly title: string;
	readonly detail: string | undefined;
	readonly errors: Record<string, string[]>;
	/** The field a validation error is about (`Details["field"]` on the server), if any. */
	readonly field: string | undefined;

	constructor(init: {
		status: number;
		errorCode: string;
		title: string;
		detail?: string;
		errors?: Record<string, string[]>;
		field?: string;
	}) {
		super(init.detail ?? init.title);
		this.name = 'ApiError';
		this.status = init.status;
		this.errorCode = init.errorCode;
		this.title = init.title;
		this.detail = init.detail;
		this.errors = init.errors ?? {};
		this.field = init.field;
	}
}

const fallbackCodes: Record<number, string> = {
	400: 'bad_request',
	401: 'unauthenticated',
	403: 'forbidden',
	404: 'not_found',
	409: 'conflict',
	412: 'concurrency_conflict',
	413: 'payload_too_large',
	429: 'rate_limited',
	503: 'unavailable'
};

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function stringArrays(value: unknown): Record<string, string[]> {
	if (!isRecord(value)) return {};
	const result: Record<string, string[]> = {};
	for (const [key, messages] of Object.entries(value)) {
		if (Array.isArray(messages)) result[key] = messages.map(String);
	}
	return result;
}

/** Builds an {@link ApiError} from a status code and a (possibly non-JSON) response body. */
export function toApiError(status: number, body: unknown, statusText = ''): ApiError {
	if (isRecord(body)) {
		return new ApiError({
			status,
			errorCode:
				typeof body.errorCode === 'string'
					? body.errorCode
					: (fallbackCodes[status] ?? 'http_error'),
			title: typeof body.title === 'string' ? body.title : statusText || `HTTP ${status}`,
			detail: typeof body.detail === 'string' ? body.detail : undefined,
			errors: stringArrays(body.errors),
			field: typeof body.field === 'string' ? body.field : undefined
		});
	}
	return new ApiError({
		status,
		errorCode: status === 0 ? 'network_error' : (fallbackCodes[status] ?? 'http_error'),
		title: statusText || (status === 0 ? 'Network error' : `HTTP ${status}`),
		detail: typeof body === 'string' && body.length > 0 ? body : undefined
	});
}

/** Reads a failed response and turns it into an {@link ApiError}. */
export async function readApiError(response: Response): Promise<ApiError> {
	let body: unknown = undefined;
	const text = await response.text().catch(() => '');
	if (text) {
		try {
			body = JSON.parse(text) as unknown;
		} catch {
			body = text;
		}
	}
	return toApiError(response.status, body, response.statusText);
}

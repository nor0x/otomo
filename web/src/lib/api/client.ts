import createClient from 'openapi-fetch';
import type { paths } from './schema';

/** Typed client for the otomo REST API. Same-origin in the browser; the dev server proxies /api. */
export const api = createClient<paths>({
	baseUrl: '',
	credentials: 'include',
	headers: { 'X-Otomo-Client': 'web' }
});

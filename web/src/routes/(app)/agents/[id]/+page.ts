import { redirect } from '@sveltejs/kit';
import { api, unwrap } from '#lib/api/client.ts';
import type { PageLoad } from './$types';

/** `/agents/[id]` opens the latest thread, or a new chat when there is none (spec 19 §5.2). */
export const load: PageLoad = async ({ params, parent }) => {
	await parent(); // the root layout configures the API client
	const page = await unwrap(
		api.GET('/api/agents/{agentId}/threads', {
			params: { path: { agentId: params.id }, query: { limit: 1 } }
		})
	);
	const latest = page.items[0];
	redirect(307, `/agents/${params.id}/threads/${latest ? latest.id : 'new'}`);
};

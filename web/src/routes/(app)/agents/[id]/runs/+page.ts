import { redirect } from '@sveltejs/kit';
import type { PageLoad } from './$types';

/** The agent's runs are in its Activity tab (spec 23 §7.3). */
export const load: PageLoad = ({ params }) => {
	redirect(308, `/agents/${params.id}/activity/runs`);
};

/** An item the profile's picker offers to add to the agent (a skill, a knowledge base). */
export interface PickItem {
	id: string;
	name: string;
	description?: string | null;
}

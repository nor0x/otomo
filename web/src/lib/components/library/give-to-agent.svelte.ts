// "Give it to an agent" (spec 23 §7.7): after something is created on a Library page, a toast offers to attach it to
// an agent. The dialog is mounted once in the app shell, because creating usually opens the new item's page.

export type GiftKind = 'skill' | 'knowledgeBase';

export interface Gift {
	kind: GiftKind;
	id: string;
	name: string;
}

class GiveToAgent {
	gift = $state<Gift | null>(null);
	open = $state(false);

	offer(gift: Gift) {
		this.gift = gift;
		this.open = true;
	}
}

export const giveToAgent = new GiveToAgent();

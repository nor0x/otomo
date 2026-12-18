import { getContext, setContext } from 'svelte';
import type { InputRequest } from '#lib/api/inputs.ts';

// The approval rule of spec 26 §6.6 (D70): inside a home surface whose theme has CSS, or whose design is a template,
// Approve and Deny open the unthemed spec 15 dialog outside the surface, so that a design cannot restyle or cover the
// controls that approve tool calls.

export interface ApprovalGuard {
	/** True when approvals must go through the dialog. */
	readonly guarded: boolean;
	/** Opens the dialog for a request. */
	open(request: InputRequest, agentName: string): void;
}

const key = Symbol('home-approval-guard');

export function setApprovalGuard(guard: ApprovalGuard): void {
	setContext(key, guard);
}

/** The guard of the surface around, or one that never guards (outside a home surface). */
export function approvalGuard(): ApprovalGuard {
	return getContext<ApprovalGuard | undefined>(key) ?? { guarded: false, open: () => {} };
}

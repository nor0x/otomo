<script lang="ts">
	import { staticAvatar } from '#lib/avatars/static-cache.ts';
	import { agentBySlug } from '#lib/mentions/directory.svelte.ts';
	import { cn } from '#lib/utils.ts';

	// `@slug` as a chip (spec 23 §7.6): the agent's 16 px static avatar, a link to its profile, and its name and
	// description on hover. An agent the directory does not know stays plain text.

	let { slug, class: className = '' }: { slug: string; class?: string } = $props();

	const agent = $derived(agentBySlug(slug));
</script>

{#if agent}
	<a
		href="/agents/{agent.id}/profile"
		class={cn(
			'inline-flex items-center gap-1 rounded-full bg-muted py-px pr-1.5 pl-0.5 align-baseline font-medium text-foreground no-underline hover:bg-muted/70',
			className
		)}
		title={agent.description ? `${agent.name} — ${agent.description}` : agent.name}
		data-testid="mention-chip"
		data-mention={agent.slug}
	>
		<img
			src={staticAvatar(agent.seed)}
			alt=""
			width="16"
			height="16"
			class="rounded-full"
		/>@{agent.slug}
	</a>
{:else}
	<span>@{slug}</span>
{/if}

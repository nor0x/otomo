<script lang="ts">
	import type { SkillSource } from '#lib/api/skills.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Where a skill came from (spec 12 §8: the source stays visible, since skill text steers the agent).
	let { source, class: className }: { source: SkillSource; class?: string } = $props();

	const tone: Record<SkillSource, string> = {
		BuiltIn: 'bg-accent text-accent-foreground',
		Uploaded: 'bg-amber-500/15 text-amber-700 dark:text-amber-300',
		Authored: 'bg-muted text-muted-foreground',
		AgentAuthored: 'bg-violet-500/15 text-violet-700 dark:text-violet-300'
	};
</script>

<span
	class={cn(
		'inline-flex items-center rounded-full px-2 py-0.5 text-xs font-medium',
		tone[source],
		className
	)}
	data-testid="skill-source"
>
	{t(`skills.source.${source}`)}
</span>

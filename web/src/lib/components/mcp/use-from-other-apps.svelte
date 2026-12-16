<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { mcpClientConfig } from '#lib/api/mcp.ts';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Settings → Use otomo from other apps (spec 13 §6.5, §7): otomo's own MCP server at /mcp, for MCP clients signed in
	// with a device token. Those clients act as the user: they can message agents and answer their questions.

	const origin = $derived(typeof window === 'undefined' ? '' : window.location.origin);
	const endpoint = $derived(`${origin}/mcp`);
	const tokenCommand = $derived(
		`curl -X POST ${origin}/api/auth/token \\\n  -H 'Content-Type: application/json' \\\n  -d '{"email":"you@example.com","password":"…","deviceName":"My MCP client","platform":"Linux"}'`
	);
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="other-apps-settings">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('otherApps.title')}</h2>
		<p class="text-sm text-muted-foreground">{t('otherApps.body')}</p>
	</div>
	<div class="flex flex-col gap-1.5">
		<h3 class="text-sm font-medium">{t('otherApps.url')}</h3>
		<code
			class="rounded-md border bg-muted/40 px-3 py-2 font-mono text-sm select-all"
			data-testid="mcp-endpoint"
		>
			{endpoint}
		</code>
	</div>
	<div class="flex flex-col gap-1.5">
		<h3 class="text-sm font-medium">{t('otherApps.token')}</h3>
		<p class="text-sm text-muted-foreground">{t('otherApps.tokenHelp')}</p>
		<pre
			{@attach scrollable}
			class="overflow-x-auto rounded-md border bg-muted/40 p-3 font-mono text-xs select-all">{tokenCommand}</pre>
	</div>
	<div class="flex flex-col gap-1.5">
		<h3 class="text-sm font-medium">{t('otherApps.config')}</h3>
		<pre
			{@attach scrollable}
			class="overflow-x-auto rounded-md border bg-muted/40 p-3 font-mono text-xs select-all">{mcpClientConfig(
				origin
			)}</pre>
	</div>
	<div class="flex flex-col gap-1">
		<h3 class="text-sm font-medium">{t('otherApps.tools')}</h3>
		<p class="text-sm text-muted-foreground">{t('otherApps.toolsList')}</p>
		<p class="text-sm text-muted-foreground">{t('otherApps.warning')}</p>
	</div>
</Card>

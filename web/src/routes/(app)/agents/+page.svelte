<script lang="ts">
	import { Bot } from '@lucide/svelte';
	import ComingSoon from '#lib/components/common/coming-soon.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<ComingSoon title={t('nav.agents')} milestone="M1" icon={Bot} />

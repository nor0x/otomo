<script lang="ts">
	import { ScrollText } from '@lucide/svelte';
	import ComingSoon from '#lib/components/common/coming-soon.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<ComingSoon title={t('nav.logs')} milestone="M1" icon={ScrollText} />

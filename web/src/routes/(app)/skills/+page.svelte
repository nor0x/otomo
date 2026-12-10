<script lang="ts">
	import { Sparkles } from '@lucide/svelte';
	import ComingSoon from '#lib/components/common/coming-soon.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<ComingSoon title={t('nav.skills')} milestone="M3" icon={Sparkles} />

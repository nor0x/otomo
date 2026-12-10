<script lang="ts">
	import { CalendarClock } from '@lucide/svelte';
	import ComingSoon from '#lib/components/common/coming-soon.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<ComingSoon title={t('nav.jobs')} milestone="M7" icon={CalendarClock} />

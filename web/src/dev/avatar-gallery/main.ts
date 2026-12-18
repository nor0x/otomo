import { mount } from 'svelte';
import Gallery from './gallery.svelte';

// A test page (spec 23 AF-01), not part of the SPA: the e2e test serves it on the server's origin with the SPA's
// Content-Security-Policy and checks that living and static avatars render without a violation.
mount(Gallery, { target: document.getElementById('gallery')! });
document.body.dataset.status = 'ready';

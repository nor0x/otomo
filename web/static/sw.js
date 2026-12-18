// otomo's service worker: Web Push only (spec 15 §6.5, spec 19 UI-14). No caching; the app always loads from the server.
// The server sends { title, body, url, tag } encrypted with aes128gcm; `url` is an app route.

self.addEventListener('push', (event) => {
	let data;
	try {
		data = event.data ? event.data.json() : {};
	} catch {
		data = { body: event.data ? event.data.text() : '' };
	}
	event.waitUntil(
		self.registration.showNotification(data.title || 'otomo', {
			body: data.body || '',
			tag: data.tag,
			data: { url: typeof data.url === 'string' ? data.url : '/' }
		})
	);
});

self.addEventListener('notificationclick', (event) => {
	event.notification.close();
	// Only routes of this app: a push payload never opens another site.
	const target = new URL(event.notification.data?.url || '/', self.location.origin);
	const url = target.origin === self.location.origin ? target.href : self.location.origin + '/';
	event.waitUntil(
		self.clients.matchAll({ type: 'window', includeUncontrolled: true }).then((windows) => {
			for (const client of windows) {
				if (new URL(client.url).origin === self.location.origin && 'focus' in client) {
					return client.navigate(url).then((c) => (c ?? client).focus());
				}
			}
			return self.clients.openWindow(url);
		})
	);
});

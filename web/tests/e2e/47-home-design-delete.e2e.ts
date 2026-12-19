import type { APIRequestContext } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { signIn } from './helpers.ts';

// Spec 26 HD-09: a design of the local pack can be deleted in Settings → Home after a confirmation; the design in use
// falls back to Room.

const headers = { 'X-Otomo-Client': 'web' };

async function local(
	request: APIRequestContext
): Promise<{ id: string; etag: string; files: string[] }> {
	const list = await request.get('/api/home/packs', { headers });
	const { items } = (await list.json()) as { items: { id: string; key: string }[] };
	const id = items.find((p) => p.key === 'local/local')!.id;
	const pack = await request.get(`/api/home/packs/${id}`, { headers });
	const body = (await pack.json()) as { files: { path: string }[] };
	return { id, etag: pack.headers()['etag'], files: body.files.map((f) => f.path) };
}

async function setHome(request: APIRequestContext, designId: string | null): Promise<void> {
	const current = await request.get('/api/preferences/home', { headers });
	const saved = await request.put('/api/preferences/home', {
		headers: { ...headers, 'If-Match': current.headers()['etag'] },
		data: { designId, phoneDesignId: null, kiosk: { hideRail: false } }
	});
	expect(saved.ok(), await saved.text()).toBe(true);
}

test('home settings: delete a local design after confirming', async ({ page }) => {
	await page.setViewportSize({ width: 1400, height: 1000 });
	await signIn(page, '/');
	const pack = await local(page.request);
	const written = await page.request.put(`/api/home/packs/${pack.id}/files`, {
		headers: { ...headers, 'If-Match': pack.etag },
		data: {
			files: {
				'designs/e2e-doomed.json': JSON.stringify({
					title: 'E2E doomed',
					layout: {
						kind: 'grid',
						blocks: [{ id: 'room', type: 'room', x: 0, y: 0, w: 12, h: 'auto' }]
					}
				}),
				'designs/e2e-doomed.css': '.x { color: red; }'
			},
			changeNote: 'e2e'
		}
	});
	expect(written.ok(), await written.text()).toBe(true);
	await setHome(page.request, 'local/local#e2e-doomed');

	try {
		await page.goto('/settings/home');
		const card = page.getByTestId('home-designs').locator('[data-ref="local/local#e2e-doomed"]');
		await expect(card).toBeVisible();

		// The trash button asks first; cancel keeps the design.
		await card.getByTestId('home-design-delete').click();
		const confirm = card.getByRole('alert');
		await expect(confirm).toContainText('E2E doomed');
		await confirm.getByRole('button', { name: 'Cancel' }).click();
		await expect(confirm).toHaveCount(0);

		await card.getByTestId('home-design-delete').click();
		await card.getByRole('alert').getByRole('button', { name: 'Delete' }).click();
		await expect(card).toHaveCount(0);

		// The design, its CSS and the preference are gone.
		const after = await local(page.request);
		expect(after.files).not.toContain('designs/e2e-doomed.json');
		expect(after.files).not.toContain('designs/e2e-doomed.css');
		await expect
			.poll(async () => {
				const pref = await page.request.get('/api/preferences/home', { headers });
				return ((await pref.json()) as { value: { designId: string | null } }).value.designId;
			})
			.toBeNull();
	} finally {
		await setHome(page.request, null);
	}
});

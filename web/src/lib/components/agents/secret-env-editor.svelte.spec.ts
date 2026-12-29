import { beforeEach, describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import type { SecretCreateRequest, SecretDto } from '#lib/api/secrets.ts';
import SecretEnvHost from '#lib/testing/secret-env-host.svelte';

// Agent editor → Sandbox & browser → Secret environment variables (spec 32 §7, AE-05) against a fake server.

const server = vi.hoisted(() => ({
	secrets: [] as SecretDto[],
	created: [] as SecretCreateRequest[]
}));

vi.mock('#lib/api/secrets.ts', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/api/secrets.ts')>();
	return {
		...original,
		listSecrets: () => Promise.resolve(structuredClone(server.secrets)),
		createSecret: (body: SecretCreateRequest) => {
			server.created.push(body);
			const secret = dto('s-new', body.name, body.value.slice(-4));
			server.secrets.push(secret);
			return Promise.resolve({ secret, etag: '"1"' });
		}
	};
});

function dto(id: string, name: string, hint: string): SecretDto {
	return {
		id,
		name,
		kind: 'Token',
		hint,
		description: null,
		lastUsedAt: null,
		usedBy: [],
		createdAt: '2026-12-01T00:00:00Z',
		updatedAt: '2026-12-01T00:00:00Z'
	};
}

beforeEach(() => {
	server.secrets = [dto('s-gh', 'GitHub token', 'ab12'), dto('s-db', 'Database', 'zz99')];
	server.created = [];
});

const map = () =>
	JSON.parse(page.getByTestId('secret-env-map').element().textContent ?? '{}') as Record<
		string,
		string
	>;

describe('secret variable editor', () => {
	it('adds a row and saves the name and the picked secret, never a value', async () => {
		await render(SecretEnvHost, { props: {} });
		await page.getByTestId('secret-env-add').click();
		await page.getByTestId('secret-env-name').fill('github_token');
		await expect.element(page.getByTestId('secret-env-name')).toHaveValue('GITHUB_TOKEN');
		await expect
			.element(page.getByRole('option', { name: 'GitHub token (••••ab12)' }))
			.toBeInTheDocument();
		await page.getByTestId('secret-env-secret').selectOptions('s-gh');

		await expect.poll(map).toEqual({ GITHUB_TOKEN: 's-gh' });

		await page.getByTestId('secret-env-remove').click();
		await expect.poll(map).toEqual({});
	});

	it('creates a secret in place and selects it', async () => {
		await render(SecretEnvHost, { props: { initial: {} } });
		await page.getByTestId('secret-env-add').click();
		await page.getByTestId('secret-env-name').fill('NPM_TOKEN');
		await page.getByTestId('secret-env-secret').selectOptions('__new__');

		const dialog = page.getByTestId('secret-create-dialog');
		await expect.element(dialog).toBeVisible();
		await dialog.getByLabelText('Name').fill('npm');
		await dialog.getByLabelText('Value', { exact: true }).fill('npm-sample-value-1234');
		await page.getByTestId('secret-create-save').click();

		await expect.poll(map).toEqual({ NPM_TOKEN: 's-new' });
		expect(server.created).toEqual([
			expect.objectContaining({ name: 'npm', value: 'npm-sample-value-1234', kind: 'Token' })
		]);
		await expect.element(dialog).not.toBeInTheDocument();
	});

	it('notes overridden template variables, missing secrets and server issues', async () => {
		await render(SecretEnvHost, {
			props: {
				initial: { GITHUB_TOKEN: 's-gh', OLD_TOKEN: 's-gone' },
				templateNames: ['GITHUB_TOKEN'],
				errors: [
					{
						field: 'sandbox.secretEnv.OLD_TOKEN',
						code: 'secret_not_found',
						message: 'The secret of OLD_TOKEN no longer exists.'
					}
				]
			}
		});

		await expect.poll(() => page.getByTestId('secret-env-row').elements().length).toBe(2);
		await expect
			.poll(() => page.getByTestId('secret-env-overrides').element().textContent)
			.toContain("Overrides the template's GITHUB_TOKEN");
		await expect.element(page.getByTestId('secret-env-missing')).toBeVisible();
		await expect.poll(() => page.getByTestId('secret-env-missing').elements().length).toBe(1);
		await expect.element(page.getByText('The secret of OLD_TOKEN no longer exists.')).toBeVisible();
		// The help says where the values go and that the agent doesn't see them.
		await expect
			.poll(() => page.getByTestId('secret-env').element().textContent)
			.toContain('never in the container');
	});

	it('follows a map changed from outside, like Discard changes', async () => {
		await render(SecretEnvHost, {
			props: { initial: { GITHUB_TOKEN: 's-gh' }, reset: { DB_PASSWORD: 's-db' } }
		});
		await expect.poll(() => page.getByTestId('secret-env-row').elements().length).toBe(1);

		await page.getByTestId('secret-env-reset').click();

		await expect.element(page.getByTestId('secret-env-name')).toHaveValue('DB_PASSWORD');
		await expect.poll(map).toEqual({ DB_PASSWORD: 's-db' });
	});
});

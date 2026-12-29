import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { page } from 'vitest/browser';
import type { SavedScreenshot } from '#lib/api/browser.ts';
import { ApiError } from '#lib/api/errors.ts';
import ScreenshotButton from './screenshot-button.svelte';
import ScreenshotToast from './screenshot-toast.svelte';

// "Screenshot" in the browser view (spec 10 §7, BR-08) with a fake save and the toast it shows.

const toast = vi.hoisted(() => ({ custom: vi.fn(), error: vi.fn(), success: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

const saved: SavedScreenshot = {
	path: 'screenshots/screenshot-20261225-120000.png',
	sizeBytes: 1234,
	url: 'https://example.com/',
	title: 'Example',
	takenAt: '2026-12-25T12:00:00Z'
};
const fullPath = '/home/agent/workspace/screenshots/screenshot-20261225-120000.png';

interface ToastProps {
	path: string;
	onopen: () => void;
	oncopy: () => void;
	oncompose: () => void;
}

describe('the screenshot button', () => {
	it('saves the visible area, spins while saving and offers the saved file', async () => {
		toast.custom.mockClear();
		let finish: (value: SavedScreenshot) => void = () => {};
		const save = vi.fn(() => new Promise<SavedScreenshot>((resolve) => (finish = resolve)));
		const onopen = vi.fn();
		const oncompose = vi.fn();
		const onsaved = vi.fn();
		const screen = await render(ScreenshotButton, {
			sandboxId: 'sb1',
			save,
			onopen,
			oncompose,
			onsaved
		});
		const root = screen.getByTestId('screenshot-button');
		const button = screen.getByTestId('screenshot-save');
		await expect.element(root).toHaveAttribute('data-state', 'idle');
		await expect.element(button).toHaveAccessibleName('Save a screenshot to the sandbox');

		await button.click();
		await expect.element(root).toHaveAttribute('data-state', 'saving');
		await expect.element(button).toBeDisabled();
		await expect.element(button).toHaveAccessibleName('Saving the screenshot…');
		expect(save).toHaveBeenCalledWith('sb1', false);

		finish(saved);
		await expect.element(root).toHaveAttribute('data-state', 'idle');
		await expect.element(button).toBeEnabled();
		expect(onsaved).toHaveBeenCalledWith(saved);
		expect(toast.custom).toHaveBeenCalledOnce();
		const [component, options] = toast.custom.mock.calls[0] as [
			unknown,
			{ componentProps: ToastProps }
		];
		expect(component).toBe(ScreenshotToast);
		const props = options.componentProps;
		expect(props.path).toBe(saved.path);
		props.onopen();
		expect(onopen).toHaveBeenCalledWith(fullPath);
		props.oncompose();
		expect(oncompose).toHaveBeenCalledWith(fullPath);
	});

	it('takes the whole page from the menu', async () => {
		const save = vi.fn(() => Promise.resolve(saved));
		const screen = await render(ScreenshotButton, {
			sandboxId: 'sb1',
			save,
			onopen: vi.fn(),
			oncompose: vi.fn()
		});
		await screen.getByRole('button', { name: 'Screenshot options' }).click();
		await page.getByRole('menuitem', { name: 'Full page' }).click();
		await vi.waitFor(() => expect(save).toHaveBeenCalledWith('sb1', true));
	});

	it('shows an error and can try again', async () => {
		toast.error.mockClear();
		const error = new ApiError({
			status: 409,
			errorCode: 'browser_not_running',
			title: 'The browser is not running.'
		});
		const save = vi.fn().mockRejectedValueOnce(error).mockResolvedValueOnce(saved);
		const screen = await render(ScreenshotButton, {
			sandboxId: 'sb1',
			save,
			onopen: vi.fn(),
			oncompose: vi.fn()
		});
		const root = screen.getByTestId('screenshot-button');
		const button = screen.getByTestId('screenshot-save');
		await button.click();
		await expect.element(root).toHaveAttribute('data-state', 'error');
		expect(toast.error).toHaveBeenCalledWith(
			'Could not save the screenshot: The browser is not running.'
		);
		await expect
			.element(button)
			.toHaveAttribute('title', 'Could not save the screenshot: The browser is not running.');

		await button.click();
		await expect.element(root).toHaveAttribute('data-state', 'idle');
		expect(save).toHaveBeenCalledTimes(2);
	});

	it('is disabled while the browser does not run', async () => {
		const save = vi.fn(() => Promise.resolve(saved));
		const screen = await render(ScreenshotButton, {
			sandboxId: 'sb1',
			disabled: true,
			save,
			onopen: vi.fn(),
			oncompose: vi.fn()
		});
		await expect.element(screen.getByTestId('screenshot-save')).toBeDisabled();
		await expect.element(screen.getByRole('button', { name: 'Screenshot options' })).toBeDisabled();
	});
});

describe('the screenshot toast', () => {
	it('shows where the file went and runs each action once, then closes', async () => {
		const actions = { onopen: vi.fn(), oncopy: vi.fn(), oncompose: vi.fn() };
		const closeToast = vi.fn();
		const screen = await render(ScreenshotToast, { path: saved.path, ...actions, closeToast });
		await expect
			.element(screen.getByTestId('screenshot-toast-path'))
			.toHaveTextContent(`Saved to ${saved.path}`);

		await screen.getByRole('button', { name: 'Open in Files' }).click();
		await screen.getByRole('button', { name: 'Copy path' }).click();
		await screen.getByRole('button', { name: 'Add to message' }).click();
		expect(actions.onopen).toHaveBeenCalledOnce();
		expect(actions.oncopy).toHaveBeenCalledOnce();
		expect(actions.oncompose).toHaveBeenCalledOnce();
		expect(closeToast).toHaveBeenCalledTimes(3);
	});
});

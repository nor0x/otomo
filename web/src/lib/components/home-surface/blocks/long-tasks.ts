// The long-task guard of spec 26 §8.5: a script block frame that blocks the page's main thread for more than 2 s is
// unloaded. The browser attributes long tasks to the frame by its `name`. Where a browser runs sandboxed frames in
// their own process, their long tasks cannot block the page and are not reported.

export const longTaskLimitMs = 2000;

const watchers = new Map<string, () => void>();
let observer: PerformanceObserver | null = null;

interface Attribution {
	containerType?: string;
	containerName?: string;
}

/** Calls `onLongTask` when the frame named `frameName` blocks the page for more than 2 s. Returns a stop function. */
export function watchLongTasks(frameName: string, onLongTask: () => void): () => void {
	watchers.set(frameName, onLongTask);
	if (!observer && typeof PerformanceObserver !== 'undefined') {
		try {
			observer = new PerformanceObserver((list) => {
				for (const entry of list.getEntries()) {
					if (entry.duration <= longTaskLimitMs) continue;
					const attribution =
						(entry as PerformanceEntry & { attribution?: Attribution[] }).attribution ?? [];
					for (const item of attribution)
						if (item.containerType === 'iframe' && item.containerName)
							watchers.get(item.containerName)?.();
				}
			});
			observer.observe({ type: 'longtask', buffered: false });
		} catch {
			observer = null;
		}
	}
	return () => {
		watchers.delete(frameName);
		if (watchers.size === 0) {
			observer?.disconnect();
			observer = null;
		}
	};
}

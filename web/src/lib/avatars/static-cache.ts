import { Avatomo, type AvatomoMood } from './avatomo.ts';

// Static avatars are `data:` images (spec 23 §5.3): each its own SVG document, so repeated faces never share gradient
// IDs and no {@html} is needed. Building one costs a few milliseconds, so the results are kept by seed and mood.

const limit = 600;
const cache = new Map<string, string>();

export function cacheKey(seed: string, mood: AvatomoMood): string {
	return `${mood}:${seed}`;
}

/** `Avatomo.toDataURI(seed, { mood })`, cached; the oldest entries go first once the cache is full. */
export function staticAvatar(seed: string, mood: AvatomoMood = 'neutral'): string {
	const key = cacheKey(seed, mood);
	const hit = cache.get(key);
	if (hit !== undefined) {
		// Refresh its place, so the least recently used entry is the one dropped.
		cache.delete(key);
		cache.set(key, hit);
		return hit;
	}
	const uri = Avatomo.toDataURI(seed, { mood });
	cache.set(key, uri);
	if (cache.size > limit) cache.delete(cache.keys().next().value!);
	return uri;
}

export function staticCacheSize(): number {
	return cache.size;
}

export function clearStaticCache(): void {
	cache.clear();
}

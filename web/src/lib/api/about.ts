import { api, unwrap, type Schemas } from './client.ts';

// About otomo (spec 20 ST-10): versions, build information and the third-party packages it ships with.

export type About = Schemas['AboutDto'];
export type ThirdPartyPackage = Schemas['ThirdPartyPackageDto'];
export type LicenseText = Schemas['LicenseTextDto'];

export const aboutQueryKeys = {
	about: ['about'] as const,
	license: (p: ThirdPartyPackage) => ['about', 'license', p.ecosystem, p.name, p.version] as const
};

export function getAbout(): Promise<About> {
	return unwrap(api.GET('/api/about'));
}

export function getLicense(p: ThirdPartyPackage): Promise<LicenseText> {
	return unwrap(
		api.GET('/api/about/license', {
			params: { query: { ecosystem: p.ecosystem, name: p.name, version: p.version } }
		})
	);
}

/** Packages whose name or license contains the search text, case-insensitively. */
export function filterPackages(packages: ThirdPartyPackage[], search: string): ThirdPartyPackage[] {
	const q = search.trim().toLowerCase();
	if (!q) return packages;
	return packages.filter(
		(p) => p.name.toLowerCase().includes(q) || p.license.toLowerCase().includes(q)
	);
}

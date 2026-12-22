#!/usr/bin/env node
// Generates src/Otomo.Server/About/third-party-licenses.json (spec 20 ST-10): every NuGet package the server and
// otomo-sandboxd ship with (transitive, from `dotnet list package`) and every npm package bundled into the web UI (the
// runtime dependencies of web/package.json, resolved through web/package-lock.json), plus the libraries of this
// repository that the web UI bundles from outside web/ (avatomo/, spec 23 §5.3, D74), listed with the ecosystem
// `vendored`. License metadata and texts come from the restored packages (the NuGet global packages folder and
// web/node_modules) and from those libraries' files themselves. Node built-ins only.
//
//   node scripts/gen-licenses.mjs           write the file
//   node scripts/gen-licenses.mjs --check   exit 1 if the file is not up to date (CI)
//
// Needs `dotnet restore` and `npm ci` (in web/) first.

import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const output = join(root, 'src/Otomo.Server/About/third-party-licenses.json');
const check = process.argv.includes('--check');

/** Projects whose packages ship: the server and the in-sandbox daemon. */
const dotnetProjects = ['src/Otomo.Server.Host', 'src/Otomo.Sandboxd'];

/** devDependencies whose runtime is compiled into the web bundle. */
const bundledDevPackages = ['svelte', '@sveltejs/kit'];

const licenseFile = /^(licen[cs]e|copying|notice)(\.(md|txt|markdown))?$/i;

function readText(path) {
	// Normalized so the output does not depend on how a package was packed.
	return readFileSync(path, 'utf8').replace(/^﻿/, '').replace(/\r\n?/g, '\n').trim();
}

function licenseTexts(dir) {
	if (!existsSync(dir)) return [];
	return readdirSync(dir)
		.filter((f) => licenseFile.test(f))
		.sort()
		.map((f) => readText(join(dir, f)));
}

// NuGet

function nugetPackagesFolder() {
	const listed = execFileSync('dotnet', ['nuget', 'locals', 'global-packages', '--list'], { encoding: 'utf8' });
	return listed.replace(/^global-packages:\s*/m, '').trim();
}

function tag(xml, name) {
	const match = new RegExp(`<${name}(\\s[^>]*)?>([\\s\\S]*?)</${name}>`).exec(xml);
	return match ? { attributes: match[1] ?? '', value: match[2].trim() } : null;
}

function attribute(attributes, name) {
	return new RegExp(`${name}="([^"]*)"`).exec(attributes)?.[1] ?? null;
}

function decode(text) {
	return text
		.replace(/&lt;/g, '<')
		.replace(/&gt;/g, '>')
		.replace(/&quot;/g, '"')
		.replace(/&apos;/g, "'")
		.replace(/&amp;/g, '&');
}

function nugetPackages() {
	const versions = new Map();
	for (const project of dotnetProjects) {
		const listed = JSON.parse(
			execFileSync('dotnet', ['list', join(root, project), 'package', '--include-transitive', '--format', 'json'], {
				encoding: 'utf8'
			})
		);
		for (const p of listed.projects ?? []) {
			for (const framework of p.frameworks ?? []) {
				for (const pkg of [...(framework.topLevelPackages ?? []), ...(framework.transitivePackages ?? [])]) {
					versions.set(`${pkg.id}@${pkg.resolvedVersion}`, { id: pkg.id, version: pkg.resolvedVersion });
				}
			}
		}
	}
	const folder = nugetPackagesFolder();
	return [...versions.values()].map(({ id, version }) => {
		const dir = join(folder, id.toLowerCase(), version.toLowerCase());
		const nuspecPath = join(dir, `${id.toLowerCase()}.nuspec`);
		if (!existsSync(nuspecPath)) throw new Error(`${id} ${version} is not restored (${nuspecPath}). Run dotnet restore.`);
		const nuspec = readFileSync(nuspecPath, 'utf8');
		const license = tag(nuspec, 'license');
		const licenseUrl = tag(nuspec, 'licenseUrl')?.value;
		const repository = /<repository\s[^>]*url="([^"]*)"/.exec(nuspec)?.[1];
		let expression = null;
		let texts = [];
		if (license && attribute(license.attributes, 'type') === 'expression') {
			expression = decode(license.value);
			texts = licenseTexts(dir);
		} else if (license && attribute(license.attributes, 'type') === 'file') {
			const file = join(dir, decode(license.value));
			texts = existsSync(file) ? [readText(file)] : licenseTexts(dir);
		} else {
			texts = licenseTexts(dir);
		}
		return {
			ecosystem: 'nuget',
			name: id,
			version,
			license: expression ?? (texts.length > 0 ? 'See license text' : 'See license URL'),
			url: decode(tag(nuspec, 'projectUrl')?.value ?? repository ?? `https://www.nuget.org/packages/${id}`),
			licenseUrl: licenseUrl ? decode(licenseUrl) : null,
			copyright: tag(nuspec, 'copyright') ? decode(tag(nuspec, 'copyright').value) : null,
			text: texts.length > 0 ? texts.join('\n\n') : null
		};
	});
}

// npm

function npmPackages() {
	const web = join(root, 'web');
	const manifest = JSON.parse(readFileSync(join(web, 'package.json'), 'utf8'));
	const lock = JSON.parse(readFileSync(join(web, 'package-lock.json'), 'utf8')).packages;

	/** Node's resolution: the nearest node_modules/<name> walking up from the dependent package. */
	function resolve(from, name) {
		let base = from;
		for (;;) {
			const candidate = base ? `${base}/node_modules/${name}` : `node_modules/${name}`;
			if (lock[candidate]) return candidate;
			if (!base) return null;
			const index = base.lastIndexOf('/node_modules/');
			base = index < 0 ? '' : base.slice(0, index);
		}
	}

	const seen = new Set();
	const queue = [...Object.keys(manifest.dependencies ?? {}), ...bundledDevPackages].map((n) => resolve('', n));
	while (queue.length > 0) {
		const key = queue.shift();
		if (!key || seen.has(key)) continue;
		const entry = lock[key];
		if (!entry || entry.optional) continue;
		seen.add(key);
		for (const name of Object.keys(entry.dependencies ?? {})) {
			queue.push(resolve(key, name));
		}
	}

	return [...seen].map((key) => {
		const dir = join(web, key);
		if (!existsSync(join(dir, 'package.json'))) throw new Error(`${key} is not installed. Run npm ci in web/.`);
		const pkg = JSON.parse(readFileSync(join(dir, 'package.json'), 'utf8'));
		const license =
			typeof pkg.license === 'string'
				? pkg.license
				: (pkg.license?.type ?? pkg.licenses?.map((l) => l.type ?? l).join(' OR ') ?? 'See license text');
		const repository = typeof pkg.repository === 'string' ? pkg.repository : pkg.repository?.url;
		const texts = licenseTexts(dir);
		return {
			ecosystem: 'npm',
			name: pkg.name,
			version: pkg.version,
			license,
			url: pkg.homepage ?? repository?.replace(/^git\+/, '').replace(/\.git$/, '') ?? `https://www.npmjs.com/package/${pkg.name}`,
			licenseUrl: null,
			copyright: null,
			text: texts.length > 0 ? texts.join('\n\n') : null
		};
	});
}

// Libraries of this repository bundled into the web UI

/** Each library's folder and the file whose header names version and license. */
const vendored = [
	{
		name: 'avatomo',
		dir: 'avatomo',
		main: 'avatomo.js',
		url: 'https://github.com/nor0x/otomo/tree/main/avatomo'
	}
];

function vendoredPackages() {
	return vendored.map(({ name, dir, main, url }) => {
		const folder = join(root, dir);
		const source = readText(join(folder, main));
		// The leading /*! … */ comment: "name vX.Y.Z — description." and "<license> License."
		const header = /^\/\*!([\s\S]*?)\*\//.exec(source)?.[1];
		if (!header) throw new Error(`${dir}/${main} has no /*! */ header.`);
		const lines = header.split('\n').map((line) => line.replace(/^\s*\*\s?/, '').trimEnd());
		const version = /\bv(\d+\.\d+\.\d+(?:-[\w.]+)?)\b/.exec(header)?.[1];
		const license = /^([\w.-]+) License\.?$/m.exec(lines.join('\n'))?.[1];
		if (!version || !license) throw new Error(`${dir}/${main}: no version or license in its header.`);
		const texts = licenseTexts(folder);
		const copyright = lines.find((line) => /^copyright\b/i.test(line)) ?? null;
		return {
			ecosystem: 'vendored',
			name,
			version,
			license,
			url,
			licenseUrl: null,
			copyright,
			text: texts.length > 0 ? texts.join('\n\n') : lines.join('\n').trim()
		};
	});
}

// Output

const packages = [...nugetPackages(), ...npmPackages(), ...vendoredPackages()]
	.filter((p, i, all) => all.findIndex((q) => q.ecosystem === p.ecosystem && q.name === p.name && q.version === p.version) === i)
	.sort((a, b) =>
		a.ecosystem === b.ecosystem
			? a.name.toLowerCase() < b.name.toLowerCase()
				? -1
				: a.name.toLowerCase() > b.name.toLowerCase()
					? 1
					: a.version < b.version
						? -1
						: 1
			: a.ecosystem < b.ecosystem
				? -1
				: 1
	);

const json = `${JSON.stringify({ schema: 'otomo.licenses/v1', packages }, null, '\t')}\n`;

if (check) {
	const current = existsSync(output) ? readFileSync(output, 'utf8') : '';
	if (current !== json) {
		const a = current.split('\n');
		const b = json.split('\n');
		let shown = 0;
		for (let n = 0; n < Math.max(a.length, b.length) && shown < 12; n++) {
			if (a[n] !== b[n]) {
				shown++;
				console.error(`DEBUG ${n + 1}: committed=${a[n]?.slice(0, 120)} | generated=${b[n]?.slice(0, 120)}`);
			}
		}
		console.error('The third-party license list is out of date. Run node scripts/gen-licenses.mjs and commit the result.');
		process.exit(1);
	}
	console.log(`The third-party license list is up to date (${packages.length} packages).`);
} else {
	writeFileSync(output, json);
	console.log(`Wrote ${packages.length} packages to ${output}.`);
}

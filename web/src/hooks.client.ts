// Runs once at start, before any route or lazy chunk loads.

// zod 4 (a dependency of OpenUI, spec 27) probes `Function("")` to decide whether to compile its object parsers.
// The production CSP has no 'unsafe-eval', so the probe would be reported as a violation every time a UI loads.
// jitless skips the probe and the compiled parsers; zod reads this config when each schema is created, so it must
// exist before zod is first evaluated.
const zodConfig = globalThis as { __zod_globalConfig?: Record<string, unknown> };
zodConfig.__zod_globalConfig = { ...zodConfig.__zod_globalConfig, jitless: true };

export {};

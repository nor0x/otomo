import { createMauiBridge } from '../../lib/native/maui-bridge.ts';
import { runChecks, type CheckResult } from './checks.ts';
import './style.css';

// A developer page (D39), not part of the SPA: plain DOM, English only.
const rows = document.getElementById('results') as HTMLTableSectionElement;
const summary = document.getElementById('summary')!;

function show(result: CheckResult) {
	const row = rows.insertRow();
	row.dataset.status = result.status;
	row.dataset.method = result.method;
	for (const text of [result.method, result.name, result.status.toUpperCase(), result.detail])
		row.insertCell().textContent = text;
}

async function main() {
	const host = window.__OTOMO_NATIVE__;
	if (!host) {
		document.body.dataset.status = 'fail';
		summary.textContent = 'No native host: open this page in a debug build of the app.';
		return;
	}
	const sideEffects = new URLSearchParams(location.search).get('sideEffects') === '1';
	const results = await runChecks(
		{ host, bridge: createMauiBridge(host), secureContext: isSecureContext, sideEffects },
		show
	);
	const count = (status: CheckResult['status']) =>
		results.filter((r) => r.status === status).length;
	const failed = count('fail');
	document.body.dataset.status = failed ? 'fail' : 'pass';
	document.body.dataset.passed = String(count('pass'));
	document.body.dataset.failed = String(failed);
	document.body.dataset.skipped = String(count('skip'));
	summary.textContent =
		`${failed ? 'FAIL' : 'PASS'}: ${count('pass')} passed, ${failed} failed, ${count('skip')} skipped` +
		(sideEffects ? ' (with side effects)' : '');
}

void main();

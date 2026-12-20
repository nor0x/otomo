// CSV data files of artifacts for the `file` query tool (spec 27 §5.6).

/** CSV as `{ rows }`: the header row gives the keys; values that parse as numbers become numbers. */
export function parseCsv(text: string): { rows: Record<string, string | number>[] } {
	const records: string[][] = [];
	let field = '';
	let record: string[] = [];
	let quoted = false;
	for (let i = 0; i < text.length; i++) {
		const c = text[i];
		if (quoted) {
			if (c === '"' && text[i + 1] === '"') {
				field += '"';
				i++;
			} else if (c === '"') quoted = false;
			else field += c;
		} else if (c === '"' && field === '') quoted = true;
		else if (c === ',') {
			record.push(field);
			field = '';
		} else if (c === '\n' || c === '\r') {
			if (c === '\r' && text[i + 1] === '\n') i++;
			record.push(field);
			records.push(record);
			record = [];
			field = '';
		} else field += c;
	}
	if (field !== '' || record.length) {
		record.push(field);
		records.push(record);
	}
	const [header, ...body] = records.filter((r) => r.some((v) => v !== ''));
	if (!header) return { rows: [] };
	const typed = (value: string): string | number => {
		const trimmed = value.trim();
		return trimmed !== '' && Number.isFinite(Number(trimmed)) ? Number(trimmed) : value;
	};
	return {
		rows: body.map((r) => Object.fromEntries(header.map((key, i) => [key, typed(r[i] ?? '')])))
	};
}

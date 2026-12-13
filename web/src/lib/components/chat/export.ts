import type {
	AssistantMessagePayload,
	CompactionPayload,
	EntryDto,
	ErrorPayload,
	NoticePayload,
	ToolResultPayload,
	UserMessagePayload
} from '#lib/api/threads.ts';
import { summarizeArguments, resultText } from './chat-items.ts';

// Export of a thread as markdown (spec 19 §6.3 thread menu). Reasoning is left out; tool calls are one line each.

export interface ExportLabels {
	you: string;
	exported: string;
	tool: string;
	error: string;
	summary: string;
}

const maxResult = 2000;

export function threadToMarkdown(
	title: string,
	agentName: string,
	entries: EntryDto[],
	labels: ExportLabels
): string {
	const results = new Map<string, ToolResultPayload>();
	for (const e of entries)
		if (e.type === 'tool.result') {
			const r = e.payload as ToolResultPayload;
			results.set(r.toolCallId, r);
		}

	const out: string[] = [`# ${title}`, '', `_${labels.exported}_`, ''];
	for (const e of entries) {
		switch (e.type) {
			case 'user.message': {
				const p = e.payload as UserMessagePayload;
				out.push(`## ${labels.you}`, '');
				if (p.text) out.push(p.text, '');
				for (const a of p.attachments) out.push(`- 📎 ${a.fileName}`);
				if (p.attachments.length) out.push('');
				break;
			}
			case 'assistant.message': {
				const p = e.payload as AssistantMessagePayload;
				if (!p.text && !p.toolCalls.length) break;
				out.push(`## ${agentName}`, '');
				if (p.text) out.push(p.text.trim(), '');
				for (const call of p.toolCalls) {
					const summary = summarizeArguments(call.name, call.argumentsJson);
					const result = results.get(call.toolCallId);
					out.push(
						`> **${labels.tool}** \`${call.name}\`${summary ? ` ${summary}` : ''}${result ? ` → ${result.status}` : ''}`
					);
					if (result) {
						let text = resultText(result).trim();
						if (text.length > maxResult) text = `${text.slice(0, maxResult)}…`;
						if (text) out.push('>', ...fence(text).map((line) => `> ${line}`));
					}
					out.push('');
				}
				break;
			}
			case 'notice':
				out.push(`_${(e.payload as NoticePayload).text}_`, '');
				break;
			case 'error':
				out.push(`**${labels.error}:** ${(e.payload as ErrorPayload).message}`, '');
				break;
			case 'compaction':
				out.push(
					`<details><summary>${labels.summary}</summary>`,
					'',
					(e.payload as CompactionPayload).summary,
					'',
					'</details>',
					''
				);
				break;
		}
	}
	return (
		out
			.join('\n')
			.replace(/\n{3,}/g, '\n\n')
			.trimEnd() + '\n'
	);
}

/** A code fence longer than any backtick run inside `text`. */
function fence(text: string): string[] {
	const longest = Math.max(2, ...Array.from(text.matchAll(/`+/g), (m) => m[0].length));
	const ticks = '`'.repeat(longest + 1);
	return [ticks, ...text.split('\n'), ticks];
}

/** A file name from a thread title. */
export function exportFileName(title: string): string {
	const base = Array.from(title, (c) => (c.charCodeAt(0) < 32 ? ' ' : c))
		.join('')
		.replace(/[\\/:*?"<>|]+/g, ' ')
		.replace(/\s+/g, ' ')
		.trim()
		.slice(0, 80);
	return `${base || 'chat'}.md`;
}

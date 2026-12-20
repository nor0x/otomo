import {
	BarChart3,
	Braces,
	Code2,
	FileBox,
	FileSpreadsheet,
	FileText,
	FileType,
	Globe,
	LayoutDashboard,
	Presentation,
	ScrollText
} from '@lucide/svelte';
import type { Component } from 'svelte';
import type { OutputKind } from '#lib/api/artifacts.ts';

/** The icon of an artifact or output kind. */
export const kindIcons: Record<OutputKind, Component> = {
	Markdown: ScrollText,
	Code: Code2,
	Chart: BarChart3,
	Html: Globe,
	Pdf: FileType,
	Docx: FileText,
	Xlsx: FileSpreadsheet,
	Pptx: Presentation,
	Json: Braces,
	Custom: FileBox,
	OpenUi: LayoutDashboard
};

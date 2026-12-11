import type { DocumentDetail, Entry, Observation, Party } from './api';
import { currencyName, name, typeName } from './labels';

/** What a read document says, flattened for export: who, when, the lines, and (for an invoice) its items. */
export interface ExportedDocument {
  fileName: string;
  merchant: string;
  /** The shop or company name as written on the paper; empty when none was read. */
  issuer: string;
  category: string;
  date: string;
  approved: boolean;
  lines: { date: string; party: string; type: string; side: string; amount: string; currency: string; description: string; status: string }[];
  items: { text: string; amount: string }[];
  itemsTotal: string;
}

const CATEGORY: Record<string, string> = {
  LedgerPage: 'صفحة دفتر', SalesInvoice: 'فاتورة مبيع', PurchaseInvoice: 'فاتورة شراء', PaymentReceipt: 'إيصال دفع',
  AccountSummary: 'كشف حساب', HandwrittenNote: 'ورقة بخط اليد', Other: 'مستند آخر', Unknown: 'غير مصنف',
};
const RESOLUTION: Record<string, string> = { Pending: 'بانتظار المراجعة', Approved: 'معتمد', Rejected: 'مرفوض', Ignored: 'متجاهل' };

export const isItem = (o: Observation) => !!o.probableMeaning && o.probableMeaning.includes('صنف');

/** Same text as AiExtractionService.IssuerMeaning on the server: the note carrying the shop/company name written on the paper. */
export const ISSUER_MEANING = 'اسم صاحب المستند على الورقة';
export const isIssuer = (o: Observation) => o.probableMeaning === ISSUER_MEANING;
export const issuerName = (detail: DocumentDetail) => detail.extraction?.observations.find(isIssuer)?.text ?? '';

/** Builds the export from the current reading; values the accountant corrected win over what was read. */
export function exportedDocument(detail: DocumentDetail, merchant: string, parties: Party[]): ExportedDocument {
  const { document: doc, extraction } = detail;
  const v = (e: Entry, p: string) => e.fields.find(f => f.path === p)?.effectiveValue ?? '';
  const items = (extraction?.observations ?? []).filter(isItem).map(o => ({ text: o.text, amount: o.amount ?? '' }));
  const sum = items.reduce((s, i) => s + (Number(i.amount) || 0), 0);
  const entries = extraction?.entries ?? [];
  return {
    fileName: doc.fileName,
    merchant,
    issuer: issuerName(detail),
    category: CATEGORY[doc.category] ?? doc.category,
    date: doc.documentDate ?? (entries.length === 1 ? v(entries[0], 'date') : ''),
    approved: doc.status === 'Approved',
    lines: entries.map(e => ({
      date: v(e, 'date'),
      party: parties.find(p => p.id === e.matchedPartyId)?.displayName ?? e.partyNameRaw ?? '',
      type: v(e, 'type') ? name(typeName, v(e, 'type')) : '',
      side: v(e, 'direction') === 'Debit' ? 'عليه' : v(e, 'direction') === 'Credit' ? 'له' : '',
      amount: v(e, 'amount'),
      currency: v(e, 'currency') ? name(currencyName, v(e, 'currency')) : '',
      description: v(e, 'description'),
      status: RESOLUTION[e.resolution] ?? e.resolution,
    })),
    items,
    itemsTotal: items.length ? String(Math.round(sum * 100) / 100) : '',
  };
}

function cell(value: string): string {
  // Quote every cell; neutralize spreadsheet formulas (a cell starting with = + - @ would run in Excel).
  const safe = /^[=+\-@]/.test(value) && !/^-?\d+(\.\d+)?$/.test(value) ? `'${value}` : value;
  return `"${safe.replace(/"/g, '""')}"`;
}

/** CSV that Excel opens correctly with Arabic text (UTF-8 BOM, CRLF line ends). */
export function toCsv(d: ExportedDocument): string {
  const rows: string[][] = [
    ['صاحب الفاتورة', d.issuer || d.merchant],
    ...(d.issuer && d.issuer !== d.merchant ? [['حساب التاجر في المنصة', d.merchant]] : []),
    ['النوع', d.category],
    ['التاريخ', d.date],
    ['الحالة', d.approved ? 'معتمد' : 'مسودة — لم تُعتمد بعد'],
    ['الصورة الأصلية', d.fileName],
    [],
    ['التاريخ', 'الطرف', 'نوع الحركة', 'عليه / له', 'المبلغ', 'العملة', 'البيان', 'حالة السطر'],
    ...d.lines.map(l => [l.date, l.party, l.type, l.side, l.amount, l.currency, l.description, l.status]),
  ];
  if (d.items.length) {
    rows.push([], ['الصنف', 'القيمة'], ...d.items.map(i => [i.text, i.amount]), ['مجموع الأصناف', d.itemsTotal]);
  }
  return '﻿' + rows.map(r => r.map(cell).join(',')).join('\r\n') + '\r\n';
}

/** Saves text as a file in the browser. */
export function download(fileName: string, text: string, type = 'text/csv;charset=utf-8') {
  const url = URL.createObjectURL(new Blob([text], { type }));
  const a = document.createElement('a');
  a.href = url;
  a.download = fileName;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

/** File name without the original extension, safe on every system. */
export function baseName(fileName: string): string {
  return (fileName.replace(/\.[^.]+$/, '').replace(/[\\/:*?"<>|]+/g, '-').trim() || 'document');
}

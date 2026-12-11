import { describe, expect, it } from 'vitest';
import type { DocumentDetail, Field } from './api';
import { baseName, exportedDocument, toCsv } from './export';

const field = (path: string, value: string | null, corrected: string | null = null): Field =>
  ({ path, extractedValue: value, correctedValue: corrected, approvedValue: null, effectiveValue: corrected ?? value, riskLevel: 'High', isConfirmed: false, confidence: 0.9 });

const detail = {
  document: { id: 'd', merchantId: 'm', status: 'AwaitingReview', duplicateSuspected: false, duplicateOf: null, fileName: 'فاتورة 1.png', mimeType: 'image/png',
    sizeBytes: 1, sha256: '', category: 'SalesInvoice', documentDate: '2026-12-11', receivedAt: '', closingReason: null, allowedTransitions: [] },
  extraction: {
    id: 'x', version: 1, createdAt: '', unresolvedCount: 1, balanceWarnings: [],
    entries: [{ id: 'e', partyNameRaw: 'ابو محمد', matchedPartyId: 'p1', matchCandidates: [], writtenBalance: null, pageNumber: 1, lineNumber: 1, resolution: 'Pending',
      resolutionReason: null, postedTransactionId: null, missingConfirmations: [],
      fields: [field('amount', '1100'), field('currency', null, 'SYP'), field('direction', 'Debit'), field('type', 'CreditSale'), field('date', '2026-12-11'), field('description', 'سكر، "رز"')] }],
    observations: [
      { id: 'o1', text: 'كيس سكر - كمية 1', probableMeaning: 'صنف في الفاتورة', amount: '300', currency: null, pageNumber: 1 },
      { id: 'o2', text: 'كيس رز', probableMeaning: 'صنف في الفاتورة', amount: '800', currency: null, pageNumber: 1 },
      { id: 'o3', text: 'سطر مشطوب', probableMeaning: 'ملغى', amount: null, currency: null, pageNumber: 1 },
      { id: 'o4', text: 'محلات الأمانة', probableMeaning: 'اسم صاحب المستند على الورقة', amount: null, currency: null, pageNumber: 1 },
    ],
  },
  runs: [], postedTransactions: [],
} as DocumentDetail;

describe('invoice export', () => {
  const d = exportedDocument(detail, 'محل النور', [{ id: 'p1', displayName: 'أحمد الخطيب' } as never]);

  it('uses corrected values and the matched party, and keeps only item notes', () => {
    expect(d.lines[0]).toMatchObject({ party: 'أحمد الخطيب', amount: '1100', side: 'عليه', status: 'بانتظار المراجعة' });
    expect(d.lines[0].currency).not.toBe('');
    expect(d.items.map(i => i.amount)).toEqual(['300', '800']);
    expect(d.itemsTotal).toBe('1100');
    expect(d.approved).toBe(false);
    expect(d.issuer).toBe('محلات الأمانة');
  });

  it('writes a CSV Excel reads as Arabic, with quotes escaped', () => {
    const csv = toCsv(d);
    expect(csv.startsWith('﻿')).toBe(true);
    expect(csv).toContain('"مسودة — لم تُعتمد بعد"');
    expect(csv).toContain('"سكر، ""رز"""');
    expect(csv).toContain('"مجموع الأصناف","1100"');
    expect(csv).toContain('"صاحب الفاتورة","محلات الأمانة"');
    expect(csv).toContain('"حساب التاجر في المنصة","محل النور"');
    expect(csv.split('\r\n').length).toBeGreaterThan(10);
  });

  it('never lets a cell run as a spreadsheet formula', () => {
    const csv = toCsv({ ...d, items: [{ text: '=HYPERLINK("x")', amount: '-5' }] });
    expect(csv).toContain(`"'=HYPERLINK(""x"")"`);
    expect(csv).toContain('"-5"');
  });

  it('makes a safe file name', () => {
    expect(baseName('فاتورة: 1/2.png')).toBe('فاتورة- 1-2');
  });
});

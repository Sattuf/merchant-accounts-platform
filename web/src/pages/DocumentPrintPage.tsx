import { useEffect } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { api, type DocumentDetail, type Merchant, type Party } from '../lib/api';
import { baseName, download, exportedDocument, toCsv } from '../lib/export';
import { formatAmount } from '../lib/labels';
import { Loading, useLoad } from '../lib/ui';

/** A clean sheet of what was read from a document, for printing or "Save as PDF". */
export function DocumentPrintPage() {
  const { d = '' } = useParams();
  const [params] = useSearchParams();
  const detail = useLoad(() => api.get<DocumentDetail>(`/documents/${d}`), [d]);
  const merchantId = detail.data?.document.merchantId ?? null;
  const merchant = useLoad(() => merchantId ? api.get<Merchant>(`/merchants/${merchantId}`) : Promise.resolve(null), [merchantId]);
  const parties = useLoad(() => merchantId ? api.get<Party[]>(`/merchants/${merchantId}/parties`) : Promise.resolve([] as Party[]), [merchantId]);
  const ready = !!detail.data && merchant.data !== undefined && parties.data !== undefined;

  useEffect(() => {
    if (!ready || params.get('print') !== '1') return;
    document.title = baseName(detail.data!.document.fileName);
    const t = window.setTimeout(() => window.print(), 300);
    return () => window.clearTimeout(t);
  }, [ready, params, detail.data]);

  if (!ready) return <Loading error={detail.error ?? merchant.error ?? parties.error} />;
  const x = exportedDocument(detail.data!, merchant.data?.name ?? '', parties.data ?? []);
  const single = x.lines.length === 1 ? x.lines[0] : null;

  return (
    <div className="sheet-wrap">
      <div className="row no-print" style={{ marginBottom: '1rem' }}>
        <Link to={`/documents/${d}`}>→ رجوع للمستند</Link>
        <span className="spacer" />
        <button onClick={() => download(`${baseName(x.fileName)}.csv`, toCsv(x))}>تنزيل Excel</button>
        <button className="primary" onClick={() => window.print()}>طباعة / حفظ PDF</button>
      </div>

      <article className="sheet">
        <header className="sheet-head">
          <div>
            <h1>{x.category}</h1>
            <div className="muted">{x.merchant}</div>
          </div>
          <dl>
            <div><dt>التاريخ</dt><dd>{x.date || single?.date || '—'}</dd></div>
            {single && <div><dt>الطرف</dt><dd>{single.party || '—'}</dd></div>}
            <div><dt>الحالة</dt><dd>{x.approved ? 'معتمد' : 'مسودة — لم تُعتمد بعد'}</dd></div>
          </dl>
        </header>

        {x.items.length > 0 && (
          <table className="sheet-table">
            <thead><tr><th style={{ width: '3rem' }}>#</th><th>الصنف</th><th className="num">القيمة</th></tr></thead>
            <tbody>{x.items.map((i, n) => <tr key={n}><td>{n + 1}</td><td>{i.text}</td><td className="num">{i.amount ? formatAmount(i.amount) : '—'}</td></tr>)}</tbody>
            <tfoot>
              <tr><th colSpan={2}>مجموع الأصناف</th><th className="num">{formatAmount(x.itemsTotal)}</th></tr>
              {single && <tr className="grand"><th colSpan={2}>إجمالي الفاتورة {single.currency && `(${single.currency})`}</th><th className="num">{single.amount ? formatAmount(single.amount) : '—'}</th></tr>}
            </tfoot>
          </table>
        )}

        {(x.items.length === 0 || x.lines.length > 1) && (
          <table className="sheet-table">
            <thead><tr><th>التاريخ</th><th>الطرف</th><th>الحركة</th><th>عليه / له</th><th className="num">المبلغ</th><th>العملة</th><th>البيان</th></tr></thead>
            <tbody>{x.lines.map((l, n) => (
              <tr key={n}><td>{l.date}</td><td>{l.party}</td><td>{l.type}</td><td>{l.side}</td><td className="num">{l.amount ? formatAmount(l.amount) : '—'}</td><td>{l.currency}</td><td>{l.description}</td></tr>
            ))}</tbody>
          </table>
        )}

        <footer className="sheet-foot muted">
          مستخرج آلياً من «{x.fileName}»{x.approved ? '' : '؛ القيم لم تُراجع وتُعتمد بعد'}.
        </footer>
      </article>
    </div>
  );
}

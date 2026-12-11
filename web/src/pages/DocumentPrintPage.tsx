import { useEffect, useState } from 'react';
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
  // Where the original image goes, remembered between invoices.
  const [layout, setLayout] = useState<'side' | 'below' | 'none'>(() => (localStorage.getItem('sheet.image') as 'side' | 'below' | 'none') ?? 'side');
  const [title, setTitle] = useState<string | null>(null);
  const choose = (l: 'side' | 'below' | 'none') => { setLayout(l); localStorage.setItem('sheet.image', l); };

  useEffect(() => {
    if (!ready || params.get('print') !== '1') return;
    document.title = baseName(detail.data!.document.fileName);
    const t = window.setTimeout(() => window.print(), 300);
    return () => window.clearTimeout(t);
  }, [ready, params, detail.data]);

  if (!ready) return <Loading error={detail.error ?? merchant.error ?? parties.error} />;
  const x = exportedDocument(detail.data!, merchant.data?.name ?? '', parties.data ?? []);
  const single = x.lines.length === 1 ? x.lines[0] : null;
  const heading = title ?? (x.issuer || x.merchant);
  const isImage = detail.data!.document.mimeType !== 'application/pdf';

  return (
    <div className="sheet-wrap">
      <div className="row no-print" style={{ marginBottom: '1rem' }}>
        <Link to={`/documents/${d}`}>→ رجوع للمستند</Link>
        <span className="spacer" />
        {isImage && <span className="row" role="group" aria-label="مكان الصورة الأصلية">
          <span className="muted small">الصورة الأصلية:</span>
          {([['side', 'بجانب الفاتورة'], ['below', 'تحتها'], ['none', 'بدون']] as const).map(([k, l]) =>
            <button key={k} className={`small ${layout === k ? 'primary' : ''}`} onClick={() => choose(k)}>{l}</button>)}
        </span>}
        <button onClick={() => download(`${baseName(x.fileName)}.csv`, toCsv({ ...x, issuer: heading }))}>تنزيل Excel</button>
        <button className="primary" onClick={() => window.print()}>طباعة / حفظ PDF</button>
      </div>

      <div className={`sheet-layout ${isImage ? layout : 'none'}`}>
      <article className="sheet">
        <header className="sheet-head">
          <div>
            <input className="sheet-title" value={heading} onChange={e => setTitle(e.target.value)} aria-label="اسم صاحب الفاتورة"
              title="مأخوذ من الورقة؛ يمكنك تعديله قبل الطباعة" placeholder="اسم المحل أو الشركة" />
            <div className="muted">{x.category}{!x.issuer && <span className="no-print faint small"> — لم يُقرأ اسم على الورقة، فاستُخدم اسم التاجر في المنصة</span>}</div>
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
      {isImage && layout !== 'none' && (
        <figure className="sheet-image">
          <figcaption className="muted small">الصورة الأصلية</figcaption>
          <img src={`/api/v1/documents/${d}/file`} alt={`الصورة الأصلية: ${x.fileName}`} />
        </figure>
      )}
      </div>
    </div>
  );
}

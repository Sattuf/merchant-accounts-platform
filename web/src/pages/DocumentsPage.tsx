import { useRef, useState, type DragEvent, type FormEvent } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { api, type DocumentSummary, type Merchant } from '../lib/api';
import { dateTime, name, statusName } from '../lib/labels';
import { Badge, Card, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';

const FILTERS: [string, string][] = [['', 'الكل'], ['AwaitingReview', 'بانتظار المراجعة'], ['Failed', 'فشلت قراءتها'], ['Unassigned', 'بلا تاجر'], ['Approved', 'معتمدة']];

/** What the accountant has to do next for a document, in plain words. */
function nextAction(d: DocumentSummary): { text: string; tone: 'neutral' | 'good' | 'warn' | 'bad' | 'info' } {
  if (d.duplicateSuspected) return { text: 'تأكد: مكرر؟', tone: 'warn' };
  switch (d.status) {
    case 'Unassigned': case 'Received': return { text: 'اختر التاجر', tone: 'warn' };
    case 'Assigned': return { text: 'جاهز للقراءة', tone: 'info' };
    case 'Processing': return { text: 'تُقرأ الآن…', tone: 'info' };
    case 'Failed': return { text: 'أعد المحاولة أو أدخل يدوياً', tone: 'bad' };
    case 'AwaitingReview': case 'InReview': return { text: 'أكمل المراجعة', tone: 'warn' };
    case 'Approved': return { text: 'مكتمل', tone: 'good' };
    default: return { text: name(statusName, d.status), tone: 'neutral' };
  }
}

export function DocumentsPage() {
  const [params, setParams] = useSearchParams();
  const status = params.get('status') ?? '';
  const docs = useLoad(() => api.get<DocumentSummary[]>(`/documents${status ? `?status=${status}` : ''}`), [status]);
  const merchants = useLoad(() => api.get<Merchant[]>('/merchants'), []);
  const merchantName = (id: string | null) => merchants.data?.find(m => m.id === id)?.name;
  const navigate = useNavigate();

  return (
    <div className="stack">
      <h1>المستندات</h1>
      <Upload merchants={merchants.data ?? []} />
      <Card title="المستندات المرفوعة" actions={
        <div className="row wrap" role="tablist">
          {FILTERS.map(([s, label]) => (
            <button key={s} className={`small ${status === s ? 'primary' : ''}`} role="tab" aria-selected={status === s}
              onClick={() => setParams(s ? { status: s } : {})}>{label}</button>
          ))}
        </div>}>
        {!docs.data ? <Loading error={docs.error} /> : docs.data.length === 0 ? <p className="muted">لا توجد مستندات هنا.</p> : (
          <table>
            <thead><tr><th>الملف</th><th>التاجر</th><th>المطلوب</th><th>الاستلام</th></tr></thead>
            <tbody>{docs.data.map(d => {
              const next = nextAction(d);
              return (
                <tr key={d.id} className="clickable" onClick={() => navigate(`/documents/${d.id}`)}>
                  <td><Link to={`/documents/${d.id}`} onClick={e => e.stopPropagation()}>{d.fileName}</Link></td>
                  <td>{merchantName(d.merchantId) ?? <span className="faint">—</span>}</td>
                  <td><Badge tone={next.tone}>{next.text}</Badge></td>
                  <td className="muted small">{dateTime(d.receivedAt)}</td>
                </tr>
              );
            })}</tbody>
          </table>
        )}
      </Card>
    </div>
  );
}

function Upload({ merchants }: { merchants: Merchant[] }) {
  const [file, setFile] = useState<File | null>(null);
  const [merchantId, setMerchantId] = useState('');
  const [over, setOver] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  const action = useAction();
  const navigate = useNavigate();

  const pick = (f: File | undefined | null) => { if (f) setFile(f); };
  const drop = (e: DragEvent) => { e.preventDefault(); setOver(false); pick(e.dataTransfer.files?.[0]); };

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    if (!file) return;
    const form = new FormData();
    form.append('file', file);
    if (merchantId) form.append('merchantId', merchantId);
    let id = '';
    if (await action.run(async () => { id = (await api.upload<DocumentSummary>('/documents', form)).id; })) navigate(`/documents/${id}`);
  };

  return (
    <Card title="رفع صفحة أو فاتورة">
      <form onSubmit={submit}>
        <div className={`dropzone ${over ? 'over' : ''}`} onClick={() => input.current?.click()}
          onDragOver={e => { e.preventDefault(); setOver(true); }} onDragLeave={() => setOver(false)} onDrop={drop}
          role="button" tabIndex={0} onKeyDown={e => { if (e.key === 'Enter' || e.key === ' ') input.current?.click(); }}>
          <span className="dz-icon">📄</span>
          {file ? <><strong>{file.name}</strong><span className="muted small">اضغط لاختيار ملف آخر</span></>
            : <><strong>اسحب الصورة إلى هنا، أو اضغط للاختيار</strong><span className="muted small">صورة (JPG أو PNG) أو PDF، حتى 20 ميغابايت</span></>}
          <input ref={input} type="file" accept="image/jpeg,image/png,application/pdf" onChange={e => pick(e.target.files?.[0])} />
        </div>
        <div className="upload-row">
          <label>لمن هذه الصفحة؟
            <select value={merchantId} onChange={e => setMerchantId(e.target.value)}>
              <option value="">اختر التاجر… (أو حدده لاحقاً)</option>
              {merchants.map(m => <option key={m.id} value={m.id}>{m.name}</option>)}
            </select>
          </label>
          <button className="primary big" disabled={action.busy || !file}>{action.busy ? 'جارٍ الرفع…' : merchantId ? 'رفع وقراءة' : 'رفع'}</button>
        </div>
        <p className="muted small" style={{ marginBottom: 0 }}>عند اختيار التاجر تبدأ القراءة الآلية فوراً. الصورة الأصلية تُحفظ كما هي.</p>
      </form>
      <ErrorBox error={action.error} />
    </Card>
  );
}

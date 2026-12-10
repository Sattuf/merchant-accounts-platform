import { useState, type FormEvent } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { api, type DocumentSummary, type Merchant } from '../lib/api';
import { dateTime, name, statusName } from '../lib/labels';
import { Badge, Card, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';

const STATUSES = ['', 'Unassigned', 'Assigned', 'AwaitingReview', 'InReview', 'Approved', 'Rejected', 'Cancelled'];

export function DocumentsPage() {
  const [params, setParams] = useSearchParams();
  const status = params.get('status') ?? '';
  const docs = useLoad(() => api.get<DocumentSummary[]>(`/documents${status ? `?status=${status}` : ''}`), [status]);
  const merchants = useLoad(() => api.get<Merchant[]>('/merchants'), []);
  const merchantName = (id: string | null) => merchants.data?.find(m => m.id === id)?.name ?? '—';

  return (
    <div className="stack">
      <Upload merchants={merchants.data ?? []} />
      <Card title="المستندات" actions={
        <select value={status} onChange={e => setParams(e.target.value ? { status: e.target.value } : {})}>
          {STATUSES.map(s => <option key={s} value={s}>{s ? name(statusName, s) : 'كل الحالات'}</option>)}
        </select>}>
        {!docs.data ? <Loading error={docs.error} /> : docs.data.length === 0 ? <p className="muted">لا توجد مستندات.</p> : (
          <table>
            <thead><tr><th>الملف</th><th>التاجر</th><th>الحالة</th><th>الاستلام</th></tr></thead>
            <tbody>{docs.data.map(d => (
              <tr key={d.id}><td><Link to={`/documents/${d.id}`}>{d.fileName}</Link>{d.duplicateSuspected && <Badge tone="warn">مكرر محتمل</Badge>}</td>
                <td>{merchantName(d.merchantId)}</td><td><Badge>{name(statusName, d.status)}</Badge></td><td>{dateTime(d.receivedAt)}</td></tr>
            ))}</tbody>
          </table>
        )}
      </Card>
    </div>
  );
}

function Upload({ merchants }: { merchants: Merchant[] }) {
  const [file, setFile] = useState<File | null>(null);
  const [merchantId, setMerchantId] = useState('');
  const action = useAction();
  const navigate = useNavigate();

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
    <Card title="رفع مستند">
      <form className="row wrap" onSubmit={submit}>
        <input type="file" accept="image/jpeg,image/png,application/pdf" onChange={e => setFile(e.target.files?.[0] ?? null)} required />
        <select value={merchantId} onChange={e => setMerchantId(e.target.value)}>
          <option value="">— بلا تاجر (يُسند لاحقاً) —</option>
          {merchants.map(m => <option key={m.id} value={m.id}>{m.name}</option>)}
        </select>
        <button className="primary" disabled={action.busy || !file}>رفع</button>
      </form>
      <p className="muted">JPEG أو PNG أو PDF حتى 20 ميغابايت. الأصل يُحفظ كما هو ولا يُعدّل.</p>
      <ErrorBox error={action.error} />
    </Card>
  );
}

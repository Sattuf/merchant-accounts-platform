import { useEffect, useState, type FormEvent } from 'react';
import { Link, useParams } from 'react-router-dom';
import { api, type AiStatus, type DocumentDetail, type Entry, type Field, type Merchant, type Party, type ProcessingRun } from '../lib/api';
import { CURRENCIES, ENTRY_TYPES, confidenceLabel, readerErrorText, currencyName, dateTime, fieldName, name, statusName, today, typeName } from '../lib/labels';
import { Badge, Card, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';

export function DocumentPage() {
  const { d = '' } = useParams();
  const detail = useLoad(() => api.get<DocumentDetail>(`/documents/${d}`), [d]);
  const merchants = useLoad(() => api.get<Merchant[]>('/merchants'), []);
  const merchantId = detail.data?.document.merchantId ?? null;
  const parties = useLoad(() => merchantId ? api.get<Party[]>(`/merchants/${merchantId}/parties`) : Promise.resolve([] as Party[]), [merchantId]);
  const ai = useLoad(() => api.get<AiStatus>('/ai/status'), []);
  const action = useAction();
  const processing = detail.data?.document.status === 'Processing';
  // While a model reads the page, refresh every few seconds until the result (or the failure) is in.
  useEffect(() => {
    if (!processing) return;
    const timer = window.setInterval(detail.reload, 3000);
    return () => window.clearInterval(timer);
  }, [processing, detail.reload]);

  if (!detail.data) return <Loading error={detail.error} />;
  const { document: doc, extraction } = detail.data;
  const act = async (path: string, body?: unknown) => { if (await action.run(() => api.post(`/documents/${d}${path}`, body))) detail.reload(); };
  const can = (s: string) => doc.allowedTransitions.includes(s);
  const partyName = (id: string | null) => parties.data?.find(p => p.id === id)?.displayName ?? '—';

  return (
    <div className="review">
      <div className="viewer">
        {doc.mimeType === 'application/pdf'
          ? <object data={`/api/v1/documents/${d}/file`} type="application/pdf" aria-label={doc.fileName}><a href={`/api/v1/documents/${d}/file`}>فتح الملف</a></object>
          : <img src={`/api/v1/documents/${d}/file`} alt={doc.fileName} />}
      </div>
      <div className="stack">
        <p className="crumbs"><Link to="/documents">← المستندات</Link></p>
        <Card title={doc.fileName} actions={<Badge>{name(statusName, doc.status)}</Badge>}>
          <p className="muted">التاجر: {merchants.data?.find(m => m.id === doc.merchantId)?.name ?? 'غير مسند'}{doc.closingReason && ` · السبب: ${doc.closingReason}`}</p>
          {doc.duplicateSuspected && (
            <div className="warn">مكرر محتمل لـ <Link to={`/documents/${doc.duplicateOf}`}>مستند سابق</Link>.
              <button className="link" onClick={() => act('/duplicate', { isDuplicate: true })}>نعم مكرر</button>
              <button className="link" onClick={() => act('/duplicate', { isDuplicate: false })}>ليس مكرراً</button></div>
          )}
          <div className="row wrap">
            {can('Assigned') && merchants.data && <AssignForm merchants={merchants.data} onAssign={id => act('/assign', { merchantId: id })} />}
            {ai.data?.enabled && doc.merchantId && can('Processing') && (
              <button className={extraction ? '' : 'primary'} onClick={() => {
                if (!extraction || window.confirm('ستُقرأ الصفحة من جديد بنسخة جديدة، وتُستبدل السطور غير المعتمدة. متابعة؟')) act('/ai-extraction');
              }}>{extraction ? 'إعادة القراءة بالذكاء الاصطناعي' : 'اقرأ بالذكاء الاصطناعي'}</button>
            )}
            {can('InReview') && <button onClick={() => act('/review/start')}>بدء المراجعة</button>}
            {can('Approved') && extraction && <button className="primary" onClick={() => act('/approve')}>اعتماد المستند</button>}
            {can('Rejected') && <button onClick={() => { const r = window.prompt('سبب الرفض:'); if (r) act('/reject', { reason: r }); }}>رفض المستند</button>}
            {can('Cancelled') && <button className="danger" onClick={() => { const r = window.prompt('سبب الإلغاء:'); if (r) act('/cancel', { reason: r }); }}>إلغاء</button>}
          </div>
          <ErrorBox error={action.error} />
        </Card>

        {processing && (
          <div className="info" role="status">⏳ جارٍ قراءة الصفحة بالذكاء الاصطناعي ({ai.data?.providers.map(p => p.split(':')[0]).join(' ثم ') || '…'}). تتحدث الصفحة وحدها عند الانتهاء.</div>
        )}
        {doc.status === 'Failed' && detail.data.runs.length > 0 && (
          <div className="warn">فشلت القراءة الآلية. أعد المحاولة أو أدخل السطور يدوياً. التفاصيل في «سجل المعالجة» أدناه.</div>
        )}

        {extraction && <>
          {extraction.balanceWarnings.length > 0 && (
            <div className="warn">الرصيد المكتوب على الصفحة لا يطابق المحسوب في {extraction.balanceWarnings.length} سطر. راجع قبل الاعتماد.</div>
          )}
          {extraction.entries.map(e => (
            <EntryCard key={e.id} entry={e} documentId={d} parties={parties.data ?? []} partyName={partyName}
              warning={extraction.balanceWarnings.find(w => w.entryId === e.id)} onChange={detail.reload} />
          ))}
          {extraction.observations.length > 0 && (
            <Card title="ملاحظات على الصفحة">
              <ul className="plain">{extraction.observations.map(o => (
                <li key={o.id}>{o.text}{o.amount && ` — ${o.amount} ${o.currency ?? ''}`}
                  <button className="link" onClick={() => act(`/observations/${o.id}/entry`)}>تحويلها إلى سطر</button></li>
              ))}</ul>
            </Card>
          )}
        </>}

        {doc.merchantId && (ai.data || ai.error) && ['Assigned', 'AwaitingReview', 'InReview', 'Failed'].includes(doc.status) &&
          <ManualExtraction documentId={d} parties={parties.data ?? []} hasExtraction={!!extraction || !!ai.data?.enabled} onDone={detail.reload} />}

        {detail.data.runs.length > 0 && <Runs runs={detail.data.runs} />}
      </div>
    </div>
  );
}

const PROVIDER: Record<string, string> = { claude: 'Claude', gemini: 'Gemini' };

function Runs({ runs }: { runs: ProcessingRun[] }) {
  return (
    <Card title="سجل المعالجة">
      <ul className="plain">{runs.map(r => (
        <li key={r.id}>
          <Badge tone={r.succeeded ? 'good' : r.succeeded === false ? 'bad' : 'neutral'}>{r.succeeded ? 'نجحت' : r.succeeded === false ? 'فشلت' : 'جارية'}</Badge>{' '}
          {r.pipelineVersion === 'manual-1' ? 'إدخال يدوي' : `قراءة آلية — ${r.provider?.split(',').map(p => PROVIDER[p] ?? p).join('، ') ?? ''}${r.model ? ` (${r.model})` : ''}`}
          {' '}<small className="muted">{dateTime(r.startedAt)}</small>
          {r.stages.filter(s => !s.succeeded).map(s => (
            <div key={s.stage} className="muted small" title={s.error ?? ''}>✗ {s.stage.replace('read:', 'قراءة ').replace('map', 'تحويل')}: {s.stage === 'map' ? s.error : readerErrorText(s.error)}</div>
          ))}
          {r.stages.some(s => !s.succeeded) && r.succeeded && <div className="muted small">نجح المزوّد الاحتياطي.</div>}
        </li>
      ))}</ul>
    </Card>
  );
}

function AssignForm({ merchants, onAssign }: { merchants: Merchant[]; onAssign: (id: string) => void }) {
  const [id, setId] = useState('');
  return (
    <span className="row">
      <select value={id} onChange={e => setId(e.target.value)}><option value="">— اختر تاجراً —</option>{merchants.map(m => <option key={m.id} value={m.id}>{m.name}</option>)}</select>
      <button disabled={!id} onClick={() => onAssign(id)}>إسناد</button>
    </span>
  );
}

function EntryCard({ entry, documentId, parties, partyName, warning, onChange }: {
  entry: Entry; documentId: string; parties: Party[]; partyName: (id: string | null) => string;
  warning?: { written: string; computed: string; difference: string }; onChange: () => void;
}) {
  const action = useAction();
  const base = `/documents/${documentId}/entries/${entry.id}`;
  const act = async (path: string, body?: unknown) => { if (await action.run(() => api.post(base + path, body))) onChange(); };
  const pending = entry.resolution === 'Pending';
  const candidates = parties.filter(p => entry.matchCandidates.includes(p.id));

  return (
    <Card title={<>سطر صفحة {entry.pageNumber}{entry.lineNumber ? ` / ${entry.lineNumber}` : ''} <small className="muted">{entry.partyNameRaw}</small></>}
      actions={<Badge tone={entry.resolution === 'Approved' ? 'good' : entry.resolution === 'Pending' ? 'warn' : 'neutral'}>{name(statusName, entry.resolution)}</Badge>}>
      <p>الطرف: <strong>{partyName(entry.matchedPartyId)}</strong>
        {pending && (
          <select value="" onChange={e => e.target.value && act('/party', { partyId: e.target.value })}>
            <option value="">{entry.matchedPartyId ? 'تغيير…' : 'اختر الطرف…'}</option>
            {candidates.length > 0 && <optgroup label="مرشحون">{candidates.map(p => <option key={p.id} value={p.id}>{p.displayName}</option>)}</optgroup>}
            <optgroup label="كل الأطراف">{parties.map(p => <option key={p.id} value={p.id}>{p.displayName}</option>)}</optgroup>
          </select>
        )}
      </p>
      <table>
        <thead><tr><th>الحقل</th><th>المقروء</th><th>المعتمد</th><th>الخطورة</th><th /></tr></thead>
        <tbody>{entry.fields.map(f => <FieldRow key={f.path} field={f} editable={pending} onConfirm={() => act(`/fields/${f.path}/confirm`)}
          onCorrect={v => act(`/fields/${f.path}/correct`, { value: v })} />)}</tbody>
      </table>
      {warning && <p className="warn">مكتوب {warning.written}، محسوب {warning.computed} (فرق {warning.difference}).</p>}
      {entry.resolutionReason && <p className="muted">السبب: {entry.resolutionReason}</p>}
      {entry.postedTransactionId && <p className="muted">رُحّل إلى الدفتر.</p>}
      {pending && (
        <div className="row wrap">
          <button onClick={() => act('/confirm-all')}>تأكيد كل الحقول</button>
          <button className="primary" disabled={entry.missingConfirmations.length > 0 || !entry.matchedPartyId} onClick={() => act('/approve')}>اعتماد وترحيل</button>
          <button onClick={() => { const r = window.prompt('سبب الرفض:'); if (r) act('/reject', { reason: r }); }}>رفض</button>
          <button className="link" onClick={() => act('/ignore')}>تجاهل</button>
          {entry.missingConfirmations.length > 0 && <small className="muted">يحتاج تأكيد: {entry.missingConfirmations.map(p => name(fieldName, p)).join('، ')}</small>}
        </div>
      )}
      <ErrorBox error={action.error} />
    </Card>
  );
}

function FieldRow({ field, editable, onConfirm, onCorrect }: { field: Field; editable: boolean; onConfirm: () => void; onCorrect: (v: string) => void }) {
  const [editing, setEditing] = useState(false);
  const [value, setValue] = useState(field.effectiveValue ?? '');
  const shown = (v: string | null) =>
    field.path === 'type' ? name(typeName, v) : field.path === 'currency' ? name(currencyName, v)
      : field.path === 'direction' ? (v === 'Debit' ? 'عليه' : v === 'Credit' ? 'له' : v ?? '—') : v ?? '—';
  return (
    <tr>
      <td>{name(fieldName, field.path)}</td>
      <td>{shown(field.extractedValue)}{field.extractedValue !== null && <Confidence value={field.confidence} />}</td>
      <td>{editing
        ? <form className="row" onSubmit={(e: FormEvent) => { e.preventDefault(); onCorrect(value); setEditing(false); }}>
            <input value={value} onChange={e => setValue(e.target.value)} autoFocus dir="auto" /><button>حفظ</button></form>
        : <>{shown(field.effectiveValue)}{field.correctedValue !== null && <small className="muted"> (مصحح)</small>}</>}</td>
      <td><Badge tone={field.riskLevel === 'High' ? 'bad' : field.riskLevel === 'Medium' ? 'warn' : 'neutral'}>{field.riskLevel === 'High' ? 'عالية' : field.riskLevel === 'Medium' ? 'متوسطة' : 'منخفضة'}</Badge></td>
      <td className="actions">{field.isConfirmed ? '✓' : editable && <>
        <button className="link" onClick={onConfirm}>تأكيد</button>
        <button className="link" onClick={() => setEditing(true)}>تصحيح</button></>}</td>
    </tr>
  );
}

function Confidence({ value }: { value: number | null }) {
  const c = confidenceLabel(value);
  if (!c) return null;
  return <small className={c.low ? 'low-confidence' : 'muted'} title="ثقة القراءة الآلية"> {c.low ? `⚠ ${c.text}` : c.text}</small>;
}

interface Row { partyId: string; partyName: string; type: string; amount: string; currency: string; date: string; description: string; pageNumber: string; lineNumber: string; writtenBalance: string }

function ManualExtraction({ documentId, parties, hasExtraction, onDone }: { documentId: string; parties: Party[]; hasExtraction: boolean; onDone: () => void }) {
  const blank = (): Row => ({ partyId: '', partyName: '', type: 'CreditSale', amount: '', currency: 'USD', date: today(), description: '', pageNumber: '1', lineNumber: '', writtenBalance: '' });
  const [rows, setRows] = useState<Row[]>([blank()]);
  const [open, setOpen] = useState(!hasExtraction);
  const action = useAction();
  const set = (i: number, k: keyof Row, v: string) => setRows(rows.map((r, j) => j === i ? { ...r, [k]: v } : r));

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    const entries = rows.map(r => ({
      partyId: r.partyId || null, partyName: r.partyName || null, type: r.type, direction: null, amount: r.amount, currency: r.currency, date: r.date,
      description: r.description || null, pageNumber: Number(r.pageNumber) || 1, lineNumber: r.lineNumber ? Number(r.lineNumber) : null, writtenBalance: r.writtenBalance || null,
    }));
    if (await action.run(() => api.post(`/documents/${documentId}/manual-extraction`, { entries }))) { setRows([blank()]); setOpen(false); onDone(); }
  };

  if (!open) return <button onClick={() => setOpen(true)}>{hasExtraction ? 'إدخال يدوي جديد (نسخة جديدة)' : 'إدخال يدوي'}</button>;
  return (
    <Card title="إدخال يدوي من الصفحة">
      <form onSubmit={submit} className="stack">
        {rows.map((r, i) => (
          <div key={i} className="row wrap entry-row">
            <select value={r.partyId} onChange={e => set(i, 'partyId', e.target.value)}>
              <option value="">— الاسم كما في الصفحة —</option>{parties.map(p => <option key={p.id} value={p.id}>{p.displayName}</option>)}
            </select>
            {!r.partyId && <input placeholder="الاسم المكتوب" value={r.partyName} onChange={e => set(i, 'partyName', e.target.value)} required />}
            <select value={r.type} onChange={e => set(i, 'type', e.target.value)}>{ENTRY_TYPES.filter(t => t !== 'OpeningBalance' && t !== 'Adjustment').map(t => <option key={t} value={t}>{name(typeName, t)}</option>)}</select>
            <input placeholder="المبلغ" inputMode="decimal" value={r.amount} onChange={e => set(i, 'amount', e.target.value)} required dir="ltr" />
            <select value={r.currency} onChange={e => set(i, 'currency', e.target.value)}>{CURRENCIES.map(c => <option key={c} value={c}>{name(currencyName, c)}</option>)}</select>
            <input type="date" value={r.date} onChange={e => set(i, 'date', e.target.value)} required />
            <input placeholder="البيان" value={r.description} onChange={e => set(i, 'description', e.target.value)} />
            <input className="short" placeholder="صفحة" inputMode="numeric" value={r.pageNumber} onChange={e => set(i, 'pageNumber', e.target.value)} />
            <input className="short" placeholder="سطر" inputMode="numeric" value={r.lineNumber} onChange={e => set(i, 'lineNumber', e.target.value)} />
            <input placeholder="الرصيد المكتوب" inputMode="decimal" value={r.writtenBalance} onChange={e => set(i, 'writtenBalance', e.target.value)} dir="ltr" />
            {rows.length > 1 && <button type="button" className="link danger" onClick={() => setRows(rows.filter((_, j) => j !== i))}>حذف</button>}
          </div>
        ))}
        <div className="row">
          <button type="button" onClick={() => setRows([...rows, { ...blank(), date: rows[rows.length - 1].date }])}>+ سطر</button>
          <button className="primary" disabled={action.busy}>حفظ للمراجعة</button>
        </div>
      </form>
      <p className="muted">الأسطر تذهب للمراجعة أولاً؛ لا شيء يُرحّل قبل التأكيد والاعتماد.</p>
      <ErrorBox error={action.error} />
    </Card>
  );
}

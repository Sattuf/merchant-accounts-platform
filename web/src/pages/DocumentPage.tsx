import { useEffect, useState, type FormEvent, type ReactNode } from 'react';
import { Link, useParams } from 'react-router-dom';
import { api, type AiStatus, type DocumentDetail, type DocumentSummary, type Entry, type Field, type Merchant, type Observation, type Party, type ProcessingRun } from '../lib/api';
import { CURRENCIES, ENTRY_TYPES, currencyName, dateTime, formatAmount, name, readerErrorText, statusName, today, typeName } from '../lib/labels';
import { Badge, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';
import { baseName, download, exportedDocument, isIssuer, isItem, toCsv } from '../lib/export';

/*
 * The review page answers three questions, top to bottom:
 *   1. Where is this document? (steps)
 *   2. What should I do now? (one "next step" box with one main button)
 *   3. Is each line right? (one card per line: who, how much, and fields colored by how sure the reading is)
 * Technical details (processing log, manual entry, other options) stay folded at the bottom.
 */

const EDIT_CURRENCIES = [...CURRENCIES, 'SYP_UNSPECIFIED'];
const REQUIRED = ['amount', 'currency', 'date', 'type', 'direction'] as const;
const FIELD_LABEL: Record<string, string> = {
  party: 'الطرف', amount: 'المبلغ', currency: 'العملة', direction: 'عليه / له', type: 'نوع الحركة', date: 'التاريخ', description: 'البيان',
};
const PROVIDER: Record<string, string> = { claude: 'Claude', gemini: 'Gemini', demo: 'تجريبي' };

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
  const { document: doc, extraction, runs } = detail.data;
  const act = async (path: string, body?: unknown) => { if (await action.run(() => api.post(`/documents/${d}${path}`, body))) detail.reload(); };
  const can = (s: string) => doc.allowedTransitions.includes(s);
  const partyList = parties.data ?? [];
  const merchant = merchants.data?.find(m => m.id === doc.merchantId);
  const aiOn = !!ai.data?.enabled;

  const entries = extraction?.entries ?? [];
  const pending = entries.filter(e => e.resolution === 'Pending');
  const ready = pending.filter(e => missing(e).length === 0);
  const items = extraction?.observations.filter(isItem) ?? [];
  // With an item list, the written total is already the entry itself; listing it again as a note invites a duplicate.
  const notes = extraction?.observations.filter(o => !isItem(o) && !isIssuer(o) && !(items.length > 0 && isTotal(o))) ?? [];
  const issuer = extraction?.observations.find(isIssuer)?.text;
  const reviewing = ['AwaitingReview', 'InReview'].includes(doc.status);

  const approveEntry = async (e: Entry) => {
    const base = `/documents/${d}/entries/${e.id}`;
    return action.run(async () => { await api.post(`${base}/confirm-all`); await api.post(`${base}/approve`); });
  };
  const approveReady = async () => {
    for (const e of ready) if (!(await approveEntry(e))) break;
    detail.reload();
  };

  return (
    <div className="review">
      <Viewer documentId={d} doc={doc} />

      <div className="stack">
        <p className="crumbs"><Link to="/documents">→ كل المستندات</Link></p>

        <section className="card doc-head">
          <div className="doc-title">
            <div>
              <h1>{doc.fileName}</h1>
              <div className="doc-meta">
                {merchant ? <>التاجر: <strong>{merchant.name}</strong></> : 'لم يُحدد التاجر بعد'}
                {issuer && issuer !== merchant?.name && <> · على الورقة: <strong>{issuer}</strong></>}
                {doc.category !== 'Unknown' && <> · {categoryName(doc.category)}</>}
                {doc.documentDate && <> · بتاريخ {doc.documentDate}</>}
              </div>
            </div>
            <Badge tone={statusTone(doc.status)}>{name(statusName, doc.status)}</Badge>
          </div>
          <Steps status={doc.status} />
        </section>

        {extraction && entries.length > 0 && (
          <div className="export-bar">
            <span><strong>تصدير {categoryName(doc.category === 'Unknown' ? 'Other' : doc.category)}</strong>
              <span className="muted small">{doc.status === 'Approved' ? ' — معتمد' : ' — مسودة بالقيم الحالية، تشمل تصحيحاتك'}</span></span>
            <span className="spacer" />
            <button onClick={() => download(`${baseName(doc.fileName)}.csv`, toCsv(exportedDocument(detail.data!, merchant?.name ?? '', partyList)))}>⬇ Excel</button>
            <Link className="button" to={`/documents/${d}/print?print=1`}>🖨 PDF / طباعة</Link>
          </div>
        )}

        {doc.duplicateSuspected && (
          <NextBox tone="warn" title="قد يكون هذا المستند مكرراً" text={<>يشبه <Link to={`/documents/${doc.duplicateOf}`}>مستنداً رُفع سابقاً</Link>. أكّد قبل المتابعة حتى لا تُسجَّل الحركات مرتين.</>}>
            <button onClick={() => act('/duplicate', { isDuplicate: false })}>ليس مكرراً، تابع</button>
            <button className="danger" onClick={() => act('/duplicate', { isDuplicate: true })}>نعم مكرر</button>
          </NextBox>
        )}

        <NextStep
          doc={doc} aiOn={aiOn} hasExtraction={!!extraction} pendingCount={pending.length} readyCount={ready.length}
          failure={runs.length > 0 && runs[0].succeeded === false ? runs[0] : null} busy={action.busy}
          merchants={merchants.data ?? []}
          onAssign={id => act('/assign', { merchantId: id })}
          onRead={() => act('/ai-extraction')}
          onApproveReady={approveReady}
          onApproveDocument={() => act('/approve')}
          canApproveDocument={can('Approved') && !!extraction}
          providers={ai.data?.providers ?? []}
        />
        <ErrorBox error={action.error} />

        {extraction && entries.length > 0 && (
          <div className="summary">
            <div><b>{entries.length}</b><span>سطر مقروء</span></div>
            <div className="s-ready"><b>{entries.length - pending.length + ready.length}</b><span>جاهز أو معتمد</span></div>
            <div className="s-todo"><b>{pending.length - ready.length}</b><span>يحتاج إكمالاً منك</span></div>
          </div>
        )}

        {extraction && extraction.balanceWarnings.length > 0 && (
          <div className="warn">الرصيد المكتوب على الصفحة لا يطابق المحسوب في {extraction.balanceWarnings.length} سطر. راجعها قبل الاعتماد.</div>
        )}

        {entries.map((e, i) => (
          <EntryCard key={e.id} index={i + 1} entry={e} documentId={d} parties={partyList}
            warning={extraction?.balanceWarnings.find(w => w.entryId === e.id)}
            onApprove={async () => { if (await approveEntry(e)) detail.reload(); }} onChange={detail.reload} />
        ))}

        {items.length > 0 && <InvoiceItems items={items} entries={entries} />}

        {notes.length > 0 && (
          <section className="card">
            <div className="card-head"><h2>ملاحظات على الصفحة</h2><span className="muted small">ما لم يُعتبر حركة: سطور مشطوبة، مجاميع، كتابة غير واضحة</span></div>
            <ul className="plain">{notes.map(o => (
              <li key={o.id} className="row between">
                <span>{o.text}{o.amount && <span className="muted"> — <span className="num">{formatAmount(o.amount)}</span> {o.currency ? name(currencyName, o.currency) : ''}</span>}
                  {o.probableMeaning && <div className="muted small">{o.probableMeaning}</div>}</span>
                {reviewing && o.amount && <button className="small" onClick={() => act(`/observations/${o.id}/entry`)}>أضفها كسطر</button>}
              </li>
            ))}</ul>
          </section>
        )}

        <MoreOptions>
          {doc.merchantId && ['Assigned', 'AwaitingReview', 'InReview', 'Failed'].includes(doc.status) &&
            <ManualExtraction documentId={d} parties={partyList} hasExtraction={!!extraction} onDone={detail.reload} />}
          {runs.length > 0 && <Runs runs={runs} />}
          <div className="row wrap">
            {aiOn && extraction && can('Processing') && doc.merchantId && (
              <button onClick={() => { if (window.confirm('ستُقرأ الصفحة من جديد، وتُستبدل السطور غير المعتمدة. متابعة؟')) act('/ai-extraction'); }}>إعادة القراءة الآلية</button>
            )}
            {can('Rejected') && <ReasonButton label="رفض المستند كله" onSubmit={r => act('/reject', { reason: r })} />}
            {can('Cancelled') && <ReasonButton label="إلغاء المستند" onSubmit={r => act('/cancel', { reason: r })} />}
          </div>
        </MoreOptions>
      </div>
    </div>
  );
}

/* ---------- Image viewer with zoom and rotation ---------- */

function Viewer({ documentId, doc }: { documentId: string; doc: DocumentSummary }) {
  const [zoom, setZoom] = useState(1);
  const [turn, setTurn] = useState(0);
  const src = `/api/v1/documents/${documentId}/file`;
  if (doc.mimeType === 'application/pdf') {
    return <div className="viewer"><object data={src} type="application/pdf" aria-label={doc.fileName}><a href={src}>فتح الملف</a></object></div>;
  }
  const step = (f: number) => setZoom(z => Math.min(4, Math.max(.5, Math.round(z * f * 10) / 10)));
  return (
    <div className="viewer">
      <div className="viewer-bar">
        <button className="small" onClick={() => step(1 / 1.25)} aria-label="تصغير">−</button>
        <span className="zoom">{Math.round(zoom * 100)}%</span>
        <button className="small" onClick={() => step(1.25)} aria-label="تكبير">+</button>
        <button className="small" onClick={() => setZoom(1)}>ملء العرض</button>
        <button className="small" onClick={() => setTurn(t => (t + 90) % 360)} aria-label="تدوير">⟳ تدوير</button>
        <span className="spacer" />
        <a className="small" href={src} target="_blank" rel="noreferrer">فتح الأصل</a>
      </div>
      <div className="viewer-canvas">
        <img src={src} alt={doc.fileName} style={{ width: `${zoom * 100}%`, transform: turn ? `rotate(${turn}deg)` : undefined }} />
      </div>
    </div>
  );
}

/* ---------- Where is the document ---------- */

function Steps({ status }: { status: string }) {
  const stage = ['Received', 'Unassigned', 'Assigned'].includes(status) ? 1 : status === 'Processing' || status === 'Failed' ? 1
    : ['AwaitingReview', 'InReview'].includes(status) ? 2 : status === 'Approved' ? 4 : 2;
  const labels = ['رفع الصورة', 'القراءة', 'المراجعة', 'الاعتماد'];
  return (
    <ol className="steps" aria-label="مراحل المستند">
      {labels.map((l, i) => {
        const cls = i < stage ? 'done' : i === stage ? (status === 'Failed' && i === 1 ? 'failed' : 'current') : '';
        return <li key={l} className={cls}>{l}</li>;
      })}
    </ol>
  );
}

/* ---------- What to do now: one box, one main button ---------- */

function NextBox({ tone, title, text, children, spinner }: { tone: 'info' | 'warn' | 'bad' | 'good'; title: string; text?: ReactNode; children?: ReactNode; spinner?: boolean }) {
  return (
    <div className={`next ${tone}`} role="status">
      {spinner && <span className="spinner" />}
      <div className="next-text"><strong>{title}</strong>{text && <span>{text}</span>}</div>
      {children && <div className="row">{children}</div>}
    </div>
  );
}

function NextStep(p: {
  doc: DocumentSummary; aiOn: boolean; hasExtraction: boolean; pendingCount: number; readyCount: number; failure: ProcessingRun | null; busy: boolean;
  merchants: Merchant[]; providers: string[]; canApproveDocument: boolean;
  onAssign: (id: string) => void; onRead: () => void; onApproveReady: () => void; onApproveDocument: () => void;
}) {
  const { doc } = p;
  if (doc.status === 'Approved') return <NextBox tone="good" title="تم اعتماد المستند ✓" text="رُحّلت حركاته إلى حسابات الأطراف." />;
  if (doc.status === 'Rejected' || doc.status === 'Cancelled')
    return <NextBox tone="bad" title={doc.status === 'Rejected' ? 'رُفض هذا المستند' : 'أُلغي هذا المستند'} text={doc.closingReason ? `السبب: ${doc.closingReason}` : undefined} />;
  if (!doc.merchantId) return (
    <NextBox tone="info" title="الخطوة التالية: لمن هذه الصفحة؟" text="اختر التاجر صاحب الدفتر لتبدأ القراءة.">
      <AssignForm merchants={p.merchants} onAssign={p.onAssign} />
    </NextBox>
  );
  if (doc.status === 'Processing') return (
    <NextBox tone="info" spinner title="يقرأ البرنامج الصفحة الآن…"
      text={`عادةً من 10 إلى 30 ثانية${p.providers.length ? ` (${p.providers.map(x => PROVIDER[x.split(':')[0]] ?? x).join(' ثم ')})` : ''}. ستظهر السطور هنا وحدها.`} />
  );
  if (doc.status === 'Failed') {
    const why = p.failure?.stages.find(s => !s.succeeded);
    return (
      <NextBox tone="bad" title="تعذّرت القراءة الآلية" text={why ? (why.stage === 'map' ? why.error ?? '' : readerErrorText(why.error)) : 'أعد المحاولة أو أدخل السطور يدوياً.'}>
        {p.aiOn && <button className="primary" disabled={p.busy} onClick={p.onRead}>أعد المحاولة</button>}
        <a className="button" href="#manual" onClick={openManual}>إدخال يدوي</a>
      </NextBox>
    );
  }
  if (!p.hasExtraction) return (
    <NextBox tone="info" title="الخطوة التالية: قراءة الصفحة" text={p.aiOn ? 'يقرأ البرنامج السطور ويقترحها عليك للمراجعة.' : 'القراءة الآلية غير مفعّلة؛ أدخل السطور يدوياً.'}>
      {p.aiOn && <button className="primary big" disabled={p.busy} onClick={p.onRead}>اقرأ الصفحة</button>}
      <a className="button" href="#manual" onClick={openManual}>إدخال يدوي</a>
    </NextBox>
  );
  if (p.pendingCount === 0) return (
    <NextBox tone="good" title="رُوجعت كل السطور" text="اعتمد المستند لإغلاقه.">
      <button className="success big" disabled={p.busy || !p.canApproveDocument} onClick={p.onApproveDocument}>اعتماد المستند</button>
    </NextBox>
  );
  const todo = p.pendingCount - p.readyCount;
  return (
    <NextBox tone={todo > 0 ? 'warn' : 'info'} title="الخطوة التالية: راجع السطور تحت"
      text={todo > 0
        ? `${p.readyCount ? `${p.readyCount} جاهز للاعتماد. ` : ''}${todo} يحتاج إكمالاً: الحقول الحمراء ناقصة أو غير مقروءة، اضغط عليها لتصحيحها.`
        : 'كل السطور مكتملة. قارنها بالصورة ثم اعتمدها.'}>
      {p.readyCount > 0 && <button className="success" disabled={p.busy} onClick={p.onApproveReady}>اعتماد الجاهز ({p.readyCount})</button>}
    </NextBox>
  );
}

function openManual() {
  const el = document.getElementById('manual') as HTMLDetailsElement | null;
  const more = document.getElementById('more') as HTMLDetailsElement | null;
  if (more) more.open = true;
  if (el) el.open = true;
}

function AssignForm({ merchants, onAssign }: { merchants: Merchant[]; onAssign: (id: string) => void }) {
  const [id, setId] = useState('');
  return (
    <>
      <select value={id} onChange={e => setId(e.target.value)} aria-label="التاجر">
        <option value="">اختر التاجر…</option>{merchants.map(m => <option key={m.id} value={m.id}>{m.name}</option>)}
      </select>
      <button className="primary" disabled={!id} onClick={() => onAssign(id)}>تأكيد</button>
    </>
  );
}

/* ---------- One line of the page ---------- */

function missing(e: Entry): string[] {
  const out: string[] = [];
  if (!e.matchedPartyId) out.push('party');
  for (const k of REQUIRED) if (!e.fields.find(f => f.path === k)?.effectiveValue) out.push(k);
  return out;
}

function show(path: string, v: string | null | undefined): string {
  if (!v) return '—';
  if (path === 'type') return name(typeName, v);
  if (path === 'currency') return name(currencyName, v);
  if (path === 'direction') return v === 'Debit' ? 'عليه (مدين)' : v === 'Credit' ? 'له (دائن)' : v;
  if (path === 'amount') return formatAmount(v);
  return v;
}

type Tone = 'clear' | 'check' | 'unclear' | 'empty' | 'edited' | 'manual';
function toneOf(f: Field | undefined): { tone: Tone; hint: string } {
  if (!f || !f.effectiveValue) return { tone: 'empty', hint: 'ناقص — اضغط لإدخاله' };
  if (f.correctedValue !== null) return { tone: 'edited', hint: 'صحّحته أنت' };
  if (f.confidence === null) return { tone: 'manual', hint: 'إدخال يدوي' };
  if (f.confidence >= .85) return { tone: 'clear', hint: `واضح (${Math.round(f.confidence * 100)}%)` };
  if (f.confidence >= .6) return { tone: 'check', hint: `تحقق منه (${Math.round(f.confidence * 100)}%)` };
  return { tone: 'unclear', hint: `غير واضح (${Math.round(f.confidence * 100)}%)` };
}

function EntryCard({ index, entry, documentId, parties, warning, onApprove, onChange }: {
  index: number; entry: Entry; documentId: string; parties: Party[];
  warning?: { written: string; computed: string; difference: string }; onApprove: () => void; onChange: () => void;
}) {
  const action = useAction();
  const base = `/documents/${documentId}/entries/${entry.id}`;
  const act = async (path: string, body?: unknown) => { if (await action.run(() => api.post(base + path, body))) onChange(); };
  const field = (p: string) => entry.fields.find(f => f.path === p);
  const party = parties.find(p => p.id === entry.matchedPartyId);
  const amount = field('amount')?.effectiveValue;
  const currency = field('currency')?.effectiveValue;
  const direction = field('direction')?.effectiveValue;

  if (entry.resolution !== 'Pending') {
    const approved = entry.resolution === 'Approved';
    return (
      <div className={`entry-done ${approved ? '' : 'closed'}`}>
        <Badge tone={approved ? 'good' : 'neutral'}>{approved ? '✓ معتمد' : name(statusName, entry.resolution)}</Badge>
        <span>{party?.displayName ?? entry.partyNameRaw ?? '—'}</span>
        {entry.resolutionReason && <span className="muted small">({entry.resolutionReason})</span>}
        <span className="num">{amount ? formatAmount(amount) : ''} {currency ? name(currencyName, currency) : ''}</span>
      </div>
    );
  }

  const gaps = missing(entry);
  const isReady = gaps.length === 0;
  return (
    <article className={`entry ${isReady ? 'ready' : 'todo'}`}>
      <header className="entry-head">
        <span className="entry-no">{index}</span>
        <div className="entry-who">
          <strong>{party?.displayName ?? (entry.partyNameRaw ? `«${entry.partyNameRaw}»` : 'طرف غير محدد')}</strong>
          <small>{party && entry.partyNameRaw && entry.partyNameRaw !== party.displayName ? `مكتوب على الصفحة: ${entry.partyNameRaw}` : !party ? 'لم يُعرف الطرف — اختره من الحقل تحت' : `سطر ${entry.lineNumber ?? '؟'} من الصفحة ${entry.pageNumber}`}</small>
        </div>
        <div className={`entry-amount ${direction ?? ''}`}>
          <b>{amount ? formatAmount(amount) : '—'} <span className="small">{currency ? name(currencyName, currency) : ''}</span></b>
          <small>{direction === 'Debit' ? 'عليه' : direction === 'Credit' ? 'له' : ''}</small>
        </div>
      </header>

      <div className="fields">
        <PartyField entry={entry} parties={parties} onPick={id => act('/party', { partyId: id })} />
        {(['amount', 'currency', 'direction', 'type', 'date'] as const).map(p =>
          <FieldTile key={p} path={p} field={field(p)} onSave={v => act(`/fields/${p}/correct`, { value: v })} />)}
        <FieldTile path="description" field={field('description')} wide onSave={v => act('/fields/description/correct', { value: v })} />
      </div>

      {warning && <p className="warn" style={{ margin: '0 1rem .75rem' }}>الرصيد المكتوب {warning.written} والمحسوب {warning.computed} (فرق {warning.difference}).</p>}

      <footer className="entry-foot">
        <span className={`msg ${isReady ? 'ready' : 'todo'}`}>
          {isReady ? 'قارن مع الصورة؛ إن كان صحيحاً اعتمده.' : `أكمل: ${gaps.map(g => FIELD_LABEL[g]).join('، ')}`}
        </span>
        <button className="success" disabled={!isReady || action.busy} onClick={onApprove}>✓ صحيح، اعتمد</button>
        <ReasonButton label="رفض" quiet onSubmit={r => act('/reject', { reason: r })} />
        <button className="quiet" onClick={() => act('/ignore')} title="ليس حركة؛ تجاهله دون تسجيل">تجاهل</button>
      </footer>
      {action.error && <div style={{ padding: '0 1rem .75rem' }}><ErrorBox error={action.error} /></div>}
    </article>
  );
}

function FieldTile({ path, field, wide, onSave }: { path: string; field: Field | undefined; wide?: boolean; onSave: (v: string) => void }) {
  const [editing, setEditing] = useState(false);
  const [value, setValue] = useState(field?.effectiveValue ?? '');
  const { tone, hint } = toneOf(field);
  const finalTone = path === 'description' && tone === 'empty' ? 'manual' : tone;

  if (editing) {
    const save = (e: FormEvent) => { e.preventDefault(); if (value) onSave(value); setEditing(false); };
    return (
      <form className={`field editing ${wide ? 'wide' : ''}`} onSubmit={save}>
        <span className="f-label">{FIELD_LABEL[path]}</span>
        <Editor path={path} value={value} onChange={setValue} />
        <div className="row"><button className="primary small">حفظ</button><button type="button" className="quiet small" onClick={() => setEditing(false)}>إلغاء</button></div>
      </form>
    );
  }
  return (
    <button type="button" className={`field ${finalTone} ${wide ? 'wide' : ''}`} onClick={() => { setValue(field?.effectiveValue ?? ''); setEditing(true); }} title="اضغط للتصحيح">
      <span className="f-label">{FIELD_LABEL[path]}</span>
      <span className="f-value">{field?.effectiveValue ? show(path, field.effectiveValue) : path === 'description' ? '—' : 'غير مقروء'}</span>
      {!(path === 'description' && !field?.effectiveValue) && <span className="f-hint">{hint}</span>}
    </button>
  );
}

function Editor({ path, value, onChange }: { path: string; value: string; onChange: (v: string) => void }) {
  if (path === 'currency') return (
    <select value={value} onChange={e => onChange(e.target.value)} autoFocus>
      <option value="">اختر…</option>{EDIT_CURRENCIES.map(c => <option key={c} value={c}>{name(currencyName, c)}</option>)}
    </select>
  );
  if (path === 'type') return (
    <select value={value} onChange={e => onChange(e.target.value)} autoFocus>
      {ENTRY_TYPES.map(t => <option key={t} value={t}>{name(typeName, t)}</option>)}
    </select>
  );
  if (path === 'direction') return (
    <select value={value} onChange={e => onChange(e.target.value)} autoFocus>
      <option value="">اختر…</option><option value="Debit">عليه (مدين)</option><option value="Credit">له (دائن)</option>
    </select>
  );
  if (path === 'date') return <input type="date" value={value} onChange={e => onChange(e.target.value)} autoFocus />;
  if (path === 'amount') return <input inputMode="decimal" dir="ltr" value={value} onChange={e => onChange(e.target.value)} autoFocus placeholder="0" />;
  return <input dir="auto" value={value} onChange={e => onChange(e.target.value)} autoFocus />;
}

function PartyField({ entry, parties, onPick }: { entry: Entry; parties: Party[]; onPick: (id: string) => void }) {
  const party = parties.find(p => p.id === entry.matchedPartyId);
  const candidates = parties.filter(p => entry.matchCandidates.includes(p.id));
  const f = entry.fields.find(x => x.path === 'party');
  const { tone, hint } = !party ? { tone: 'empty' as Tone, hint: 'اختر الطرف' }
    : f?.effectiveValue && f.correctedValue === null && f.confidence !== null ? toneOf(f) : { tone: 'edited' as Tone, hint: 'محدد' };
  return (
    <label className={`field ${tone}`}>
      <span className="f-label">{FIELD_LABEL.party}</span>
      <select value={entry.matchedPartyId ?? ''} onChange={e => e.target.value && onPick(e.target.value)} style={{ minHeight: 34, padding: '.25rem .4rem' }}>
        <option value="">{entry.partyNameRaw ? `«${entry.partyNameRaw}» — اختر…` : 'اختر…'}</option>
        {candidates.length > 0 && <optgroup label="مقترح">{candidates.map(p => <option key={p.id} value={p.id}>{p.displayName}</option>)}</optgroup>}
        <optgroup label="كل الأطراف">{parties.map(p => <option key={p.id} value={p.id}>{p.displayName}</option>)}</optgroup>
      </select>
      <span className="f-hint">{hint}</span>
    </label>
  );
}

function ReasonButton({ label, onSubmit, quiet }: { label: string; onSubmit: (reason: string) => void; quiet?: boolean }) {
  const [open, setOpen] = useState(false);
  const [reason, setReason] = useState('');
  if (!open) return <button className={quiet ? 'quiet' : 'danger'} onClick={() => setOpen(true)}>{label}</button>;
  return (
    <form className="reason" onSubmit={e => { e.preventDefault(); if (reason.trim()) { onSubmit(reason.trim()); setOpen(false); setReason(''); } }}>
      <input placeholder="اكتب السبب…" value={reason} onChange={e => setReason(e.target.value)} autoFocus />
      <button className="danger small" disabled={!reason.trim()}>{label}</button>
      <button type="button" className="quiet small" onClick={() => setOpen(false)}>إلغاء</button>
    </form>
  );
}

/* ---------- Invoice items: check the total against the items ---------- */

function isTotal(o: Observation) { return /مجموع|إجمالي|اجمالي/.test(`${o.probableMeaning ?? ''} ${o.text}`); }

function InvoiceItems({ items, entries }: { items: Observation[]; entries: Entry[] }) {
  const sum = items.reduce((s, o) => s + (Number(o.amount) || 0), 0);
  const total = entries.length === 1 ? Number(entries[0].fields.find(f => f.path === 'amount')?.effectiveValue) : NaN;
  const matches = !Number.isNaN(total) && Math.abs(total - sum) < 0.005;
  return (
    <section className="card">
      <div className="card-head"><h2>أصناف الفاتورة ({items.length})</h2><span className="muted small">للتحقق من الإجمالي فقط؛ لا تُسجَّل كحركات</span></div>
      <table className="items-table">
        <thead><tr><th>الصنف كما قُرئ</th><th className="num">القيمة</th></tr></thead>
        <tbody>{items.map(o => <tr key={o.id}><td>{o.text}</td><td className="num">{o.amount ? formatAmount(o.amount) : '—'}</td></tr>)}</tbody>
        <tfoot><tr><th>المجموع</th><th className="num">{formatAmount(String(sum))}</th></tr></tfoot>
      </table>
      {!Number.isNaN(total) && (
        <div className={`check-line ${matches ? 'match' : 'diff'}`}>
          {matches ? '✓ مجموع الأصناف يطابق إجمالي الفاتورة' : `مجموع الأصناف ${formatAmount(String(sum))} لا يطابق الإجمالي ${formatAmount(String(total))}. راجع الأرقام مع الصورة.`}
        </div>
      )}
    </section>
  );
}

/* ---------- Folded: manual entry, processing log, other options ---------- */

function MoreOptions({ children }: { children: ReactNode }) {
  return (
    <details className="card" id="more">
      <summary>خيارات أخرى: إدخال يدوي، سجل القراءة، رفض أو إلغاء</summary>
      <div className="stack" style={{ marginTop: '1rem' }}>{children}</div>
    </details>
  );
}

function Runs({ runs }: { runs: ProcessingRun[] }) {
  return (
    <details>
      <summary>سجل القراءة ({runs.length})</summary>
      <ul className="plain log" style={{ marginTop: '.5rem' }}>{runs.map(r => (
        <li key={r.id}>
          <div className="row">
            <Badge tone={r.succeeded ? 'good' : r.succeeded === false ? 'bad' : 'neutral'}>{r.succeeded ? 'نجحت' : r.succeeded === false ? 'فشلت' : 'جارية'}</Badge>
            <span>{r.pipelineVersion === 'manual-1' ? 'إدخال يدوي' : `قراءة آلية — ${r.provider?.split(',').map(p => PROVIDER[p] ?? p).join('، ') ?? ''}`}</span>
            {r.model && <span className="faint small">{r.model}</span>}
            <span className="spacer" /><span className="muted small">{dateTime(r.startedAt)}</span>
          </div>
          {r.stages.filter(s => !s.succeeded).map(s => (
            <div key={s.stage} className="muted small" title={s.error ?? ''}>✗ {s.stage.replace('read:', 'قراءة ').replace('map', 'تحويل')}: {s.stage === 'map' ? s.error : readerErrorText(s.error)}</div>
          ))}
          {r.stages.some(s => !s.succeeded) && r.succeeded && <div className="muted small">نجح بديل بعد ذلك.</div>}
        </li>
      ))}</ul>
    </details>
  );
}

interface Row { partyId: string; partyName: string; type: string; amount: string; currency: string; date: string; description: string; pageNumber: string; lineNumber: string; writtenBalance: string }

function ManualExtraction({ documentId, parties, hasExtraction, onDone }: { documentId: string; parties: Party[]; hasExtraction: boolean; onDone: () => void }) {
  const blank = (): Row => ({ partyId: '', partyName: '', type: 'CreditSale', amount: '', currency: 'USD', date: today(), description: '', pageNumber: '1', lineNumber: '', writtenBalance: '' });
  const [rows, setRows] = useState<Row[]>([blank()]);
  const action = useAction();
  const set = (i: number, k: keyof Row, v: string) => setRows(rows.map((r, j) => j === i ? { ...r, [k]: v } : r));

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    const entries = rows.map(r => ({
      partyId: r.partyId || null, partyName: r.partyName || null, type: r.type, direction: null, amount: r.amount, currency: r.currency, date: r.date,
      description: r.description || null, pageNumber: Number(r.pageNumber) || 1, lineNumber: r.lineNumber ? Number(r.lineNumber) : null, writtenBalance: r.writtenBalance || null,
    }));
    if (await action.run(() => api.post(`/documents/${documentId}/manual-extraction`, { entries }))) { setRows([blank()]); onDone(); }
  };

  return (
    <details id="manual">
      <summary>{hasExtraction ? 'إدخال يدوي (يستبدل السطور غير المعتمدة بنسخة جديدة)' : 'إدخال السطور يدوياً'}</summary>
      <form onSubmit={submit} className="stack" style={{ marginTop: '.75rem' }}>
        {rows.map((r, i) => (
          <div key={i} className="manual-grid">
            <label>الطرف
              <select value={r.partyId} onChange={e => set(i, 'partyId', e.target.value)}>
                <option value="">اسم جديد…</option>{parties.map(p => <option key={p.id} value={p.id}>{p.displayName}</option>)}
              </select>
            </label>
            {!r.partyId && <label>الاسم كما على الصفحة<input value={r.partyName} onChange={e => set(i, 'partyName', e.target.value)} required /></label>}
            <label>نوع الحركة
              <select value={r.type} onChange={e => set(i, 'type', e.target.value)}>{ENTRY_TYPES.filter(t => t !== 'OpeningBalance' && t !== 'Adjustment').map(t => <option key={t} value={t}>{name(typeName, t)}</option>)}</select>
            </label>
            <label>المبلغ<input inputMode="decimal" value={r.amount} onChange={e => set(i, 'amount', e.target.value)} required dir="ltr" /></label>
            <label>العملة<select value={r.currency} onChange={e => set(i, 'currency', e.target.value)}>{CURRENCIES.map(c => <option key={c} value={c}>{name(currencyName, c)}</option>)}</select></label>
            <label>التاريخ<input type="date" value={r.date} onChange={e => set(i, 'date', e.target.value)} required /></label>
            <label className="span2">البيان<input value={r.description} onChange={e => set(i, 'description', e.target.value)} /></label>
            <label>الرصيد المكتوب (اختياري)<input inputMode="decimal" value={r.writtenBalance} onChange={e => set(i, 'writtenBalance', e.target.value)} dir="ltr" /></label>
            <label>رقم السطر (اختياري)<input inputMode="numeric" value={r.lineNumber} onChange={e => set(i, 'lineNumber', e.target.value)} /></label>
            {rows.length > 1 && <button type="button" className="quiet danger" onClick={() => setRows(rows.filter((_, j) => j !== i))}>حذف هذا السطر</button>}
          </div>
        ))}
        <div className="row">
          <button type="button" onClick={() => setRows([...rows, { ...blank(), date: rows[rows.length - 1].date }])}>+ سطر آخر</button>
          <button className="primary" disabled={action.busy}>حفظ للمراجعة</button>
        </div>
        <p className="muted small">السطور تذهب للمراجعة أولاً؛ لا شيء يُسجَّل قبل اعتمادك.</p>
        <ErrorBox error={action.error} />
      </form>
    </details>
  );
}

/* ---------- Small helpers ---------- */

function statusTone(s: string): 'neutral' | 'good' | 'warn' | 'bad' {
  return s === 'Approved' ? 'good' : s === 'Failed' || s === 'Rejected' || s === 'Cancelled' ? 'bad' : s === 'AwaitingReview' || s === 'InReview' ? 'warn' : 'neutral';
}

function categoryName(c: string): string {
  return ({ LedgerPage: 'صفحة دفتر', SalesInvoice: 'فاتورة مبيع', PurchaseInvoice: 'فاتورة شراء', PaymentReceipt: 'إيصال دفع', AccountSummary: 'كشف حساب', HandwrittenNote: 'ورقة بخط اليد', Other: 'مستند آخر' } as Record<string, string>)[c] ?? c;
}

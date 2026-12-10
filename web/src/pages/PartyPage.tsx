import { useRef, useState, type FormEvent } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { api, newKey, type Balances, type ConversionPreview, type PartyDetail, type Statement, type StatementSummary, type Transaction } from '../lib/api';
import { CURRENCIES, currencyName, ENTRY_TYPES, formatAmount, name, originName, policyName, sideName, statusName, today, typeName } from '../lib/labels';
import { Badge, Card, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';

export function PartyPage() {
  const { m = '', p = '' } = useParams();
  const detail = useLoad(() => api.get<PartyDetail>(`/merchants/${m}/parties/${p}`), [m, p]);
  const balances = useLoad(() => api.get<Balances>(`/merchants/${m}/parties/${p}/balances`), [m, p]);
  const reload = () => { detail.reload(); balances.reload(); };

  if (!detail.data) return <Loading error={detail.error} />;
  const { party, transactions } = detail.data;
  return (
    <div className="stack">
      <p className="crumbs"><Link to={`/merchants/${m}`}>← التاجر</Link></p>
      <h1>{party.displayName} <small className="muted">سياسة السعر: {name(policyName, party.effectiveRatePolicy)}</small></h1>

      <Card title="الأرصدة">
        {!balances.data ? <Loading error={balances.error} /> : balances.data.currencies.length === 0 ? <p className="muted">لا توجد حركات مرحّلة.</p> : (
          <div className="grid">{balances.data.currencies.map(c => (
            <div key={c.currency} className={`balance ${c.side}`}>
              <div className="muted">{name(currencyName, c.currency)}</div>
              <div className="big num">{formatAmount(c.closing.replace(/^-/, ''))}</div>
              <div>{sideName(c.side)}</div>
            </div>
          ))}</div>
        )}
      </Card>

      <Card title="الحركات">
        <TransactionsTable merchantId={m} transactions={transactions} onChange={reload} />
      </Card>
      <NewTransaction merchantId={m} partyId={p} onDone={reload} />
      <ConversionForm merchantId={m} partyId={p} payments={transactions.filter(t => t.status === 'Posted' && (t.type === 'PaymentReceived' || t.type === 'PaymentMade'))} onDone={reload} />
      <Statements merchantId={m} partyId={p} />
    </div>
  );
}

function TransactionsTable({ merchantId, transactions, onChange }: { merchantId: string; transactions: Transaction[]; onChange: () => void }) {
  const action = useAction();
  const run = async (fn: () => Promise<unknown>) => { if (await action.run(fn)) onChange(); };
  const reverse = (t: Transaction) => {
    const reason = window.prompt('سبب العكس:');
    if (reason) run(() => api.post(`/merchants/${merchantId}/transactions/${t.id}/reverse`, { reason }));
  };
  if (transactions.length === 0) return <p className="muted">لا توجد حركات.</p>;
  return (
    <>
      <ErrorBox error={action.error} />
      <table>
        <thead><tr><th>التاريخ</th><th>النوع</th><th>البيان</th><th>مدين (عليه)</th><th>دائن (له)</th><th>العملة</th><th>الحالة</th><th>الأصل</th><th /></tr></thead>
        <tbody>{transactions.map(t => (
          <tr key={t.id} className={t.status === 'Reversed' ? 'dim' : ''}>
            <td>{t.date}</td>
            <td>{name(typeName, t.type)}</td>
            <td>{t.description}{t.reversalReason && <small className="muted"> — {t.reversalReason}</small>}
              {t.supportingDocuments.map(d => <Link key={d} to={`/documents/${d}`} className="doc-link"> 📎</Link>)}</td>
            <td className="num">{t.direction === 'Debit' ? formatAmount(t.amount) : ''}</td>
            <td className="num">{t.direction === 'Credit' ? formatAmount(t.amount) : ''}</td>
            <td>{t.currency}</td>
            <td><Badge tone={t.status === 'Posted' ? 'good' : t.status === 'Draft' ? 'warn' : 'neutral'}>{name(statusName, t.status)}</Badge></td>
            <td>{name(originName, t.origin)}</td>
            <td className="actions">
              {t.status === 'Draft' && <>
                <button className="link" disabled={action.busy} onClick={() => run(() => api.post(`/merchants/${merchantId}/transactions/${t.id}/post`))}>ترحيل</button>
                <button className="link danger" disabled={action.busy} onClick={() => window.confirm('حذف المسودة؟') && run(() => api.del(`/merchants/${merchantId}/transactions/${t.id}`))}>حذف</button>
              </>}
              {t.status === 'Posted' && !t.conversionId && t.type !== 'Reversal' &&
                <button className="link" disabled={action.busy} onClick={() => reverse(t)}>عكس</button>}
            </td>
          </tr>
        ))}</tbody>
      </table>
    </>
  );
}

function NewTransaction({ merchantId, partyId, onDone }: { merchantId: string; partyId: string; onDone: () => void }) {
  const empty = { type: 'CreditSale', direction: 'Debit', amount: '', currency: 'USD', date: today(), description: '' };
  const [form, setForm] = useState(empty);
  const key = useRef(newKey());   // one key per intended transaction: a retry after a network error cannot post twice
  const action = useAction();
  const set = (k: keyof typeof form) => (e: { target: { value: string } }) => setForm({ ...form, [k]: e.target.value });

  const submit = async (postNow: boolean) => {
    const body = {
      partyId, type: form.type, direction: form.type === 'OpeningBalance' || form.type === 'Adjustment' ? form.direction : null,
      amount: form.amount, currency: form.currency, date: form.date, description: form.description || null, postNow,
    };
    if (await action.run(() => api.post(`/merchants/${merchantId}/transactions`, body, key.current))) {
      key.current = newKey();
      setForm({ ...empty, currency: form.currency, date: form.date });
      onDone();
    }
  };

  return (
    <Card title="حركة جديدة">
      <form className="row wrap" onSubmit={(e: FormEvent) => { e.preventDefault(); submit(true); }} onChange={() => { key.current = newKey(); }}>
        <label>النوع<select value={form.type} onChange={set('type')}>{ENTRY_TYPES.map(t => <option key={t} value={t}>{name(typeName, t)}</option>)}</select></label>
        {(form.type === 'OpeningBalance' || form.type === 'Adjustment') && (
          <label>الاتجاه<select value={form.direction} onChange={set('direction')}><option value="Debit">عليه (مدين)</option><option value="Credit">له (دائن)</option></select></label>
        )}
        <label>المبلغ<input inputMode="decimal" value={form.amount} onChange={set('amount')} required dir="ltr" /></label>
        <label>العملة<select value={form.currency} onChange={set('currency')}>{CURRENCIES.map(c => <option key={c} value={c}>{name(currencyName, c)}</option>)}</select></label>
        <label>التاريخ<input type="date" value={form.date} onChange={set('date')} required /></label>
        <label className="grow">البيان<input value={form.description} onChange={set('description')} /></label>
        <button className="primary" disabled={action.busy}>ترحيل</button>
        <button type="button" disabled={action.busy} onClick={() => submit(false)}>حفظ كمسودة</button>
      </form>
      <ErrorBox error={action.error} />
    </Card>
  );
}

function ConversionForm({ merchantId, partyId, payments, onDone }: { merchantId: string; partyId: string; payments: Transaction[]; onDone: () => void }) {
  const [paymentId, setPaymentId] = useState('');
  const [sourceAmount, setSourceAmount] = useState('');
  const [sourceCurrency, setSourceCurrency] = useState('SYP_OLD');
  const [targetCurrency, setTargetCurrency] = useState('USD');
  const [direction, setDirection] = useState('Credit');
  const [manualRate, setManualRate] = useState('');
  const [preview, setPreview] = useState<ConversionPreview | null>(null);
  const key = useRef(newKey());
  const action = useAction();

  const body = () => paymentId
    ? { partyId, relatedPaymentId: paymentId, targetCurrency, manualRate: manualRate || null }
    : { partyId, sourceAmount, sourceCurrency, targetCurrency, targetLegDirection: direction, manualRate: manualRate || null };

  const changed = () => { setPreview(null); key.current = newKey(); };

  return (
    <Card title="تصفية بين العملات">
      <form className="row wrap" onChange={changed} onSubmit={async (e: FormEvent) => {
        e.preventDefault();
        await action.run(async () => setPreview(await api.post<ConversionPreview>(`/merchants/${merchantId}/conversions/preview`, body())));
      }}>
        <label>دفعة مرتبطة
          <select value={paymentId} onChange={e => setPaymentId(e.target.value)}>
            <option value="">— بلا دفعة (تحويل مبلغ) —</option>
            {payments.map(t => <option key={t.id} value={t.id}>{t.date} · {name(typeName, t.type)} · {formatAmount(t.amount)} {t.currency}</option>)}
          </select>
        </label>
        {!paymentId && <>
          <label>المبلغ<input inputMode="decimal" value={sourceAmount} onChange={e => setSourceAmount(e.target.value)} required dir="ltr" /></label>
          <label>من<select value={sourceCurrency} onChange={e => setSourceCurrency(e.target.value)}>{CURRENCIES.map(c => <option key={c} value={c}>{name(currencyName, c)}</option>)}</select></label>
          <label>الاتجاه في العملة الهدف<select value={direction} onChange={e => setDirection(e.target.value)}><option value="Credit">له (يخفض ما عليه)</option><option value="Debit">عليه</option></select></label>
        </>}
        <label>إلى<select value={targetCurrency} onChange={e => setTargetCurrency(e.target.value)}>{CURRENCIES.map(c => <option key={c} value={c}>{name(currencyName, c)}</option>)}</select></label>
        <label>سعر يدوي (اختياري)<input inputMode="decimal" value={manualRate} onChange={e => setManualRate(e.target.value)} dir="ltr" /></label>
        <button disabled={action.busy}>معاينة</button>
      </form>
      <ErrorBox error={action.error} />
      {preview && (
        <div className="preview">
          <p><strong>{formatAmount(preview.sourceAmount)} {name(currencyName, preview.sourceCurrency)}</strong> ← <strong>{formatAmount(preview.targetAmount)} {name(currencyName, preview.targetCurrency)}</strong></p>
          <p className="muted">{preview.kind === 'Redenomination' ? 'تغيير فئة العملة بلا سعر صرف' :
            `السعر ${preview.rate?.appliedRate} (${name(policyName, preview.effectivePolicy)})${preview.rate?.isDerived ? ' — مشتق' : ''}${preview.rate?.isOverride ? ' — يدوي' : ''}`}</p>
          <button className="primary" disabled={action.busy} onClick={async () => {
            if (await action.run(() => api.post(`/merchants/${merchantId}/conversions`, body(), key.current))) { setPreview(null); key.current = newKey(); onDone(); }
          }}>تأكيد وترحيل</button>
        </div>
      )}
    </Card>
  );
}

function Statements({ merchantId, partyId }: { merchantId: string; partyId: string }) {
  const list = useLoad(() => api.get<StatementSummary[]>(`/merchants/${merchantId}/parties/${partyId}/statements`), [merchantId, partyId]);
  const [from, setFrom] = useState(today().slice(0, 8) + '01');
  const [to, setTo] = useState(today());
  const [mode, setMode] = useState('PerCurrency');
  const action = useAction();
  const navigate = useNavigate();

  const generate = async (e: FormEvent) => {
    e.preventDefault();
    let id = '';
    const ok = await action.run(async () => {
      id = (await api.post<Statement>(`/merchants/${merchantId}/parties/${partyId}/statements`, { from, to, displayMode: mode, consolidationCurrency: mode === 'Consolidated' ? 'USD' : null })).summary.id;
    });
    if (ok) navigate(`/merchants/${merchantId}/statements/${id}`);
  };

  return (
    <Card title="كشوف الحساب">
      <form className="row wrap" onSubmit={generate}>
        <label>من<input type="date" value={from} onChange={e => setFrom(e.target.value)} required /></label>
        <label>إلى<input type="date" value={to} onChange={e => setTo(e.target.value)} required /></label>
        <label>العرض<select value={mode} onChange={e => setMode(e.target.value)}><option value="PerCurrency">لكل عملة</option><option value="Consolidated">مع معادل بالدولار</option></select></label>
        <button className="primary" disabled={action.busy}>توليد كشف</button>
      </form>
      <ErrorBox error={action.error} />
      {!list.data ? <Loading error={list.error} /> : list.data.length > 0 && (
        <ul className="plain">{list.data.map(s => (
          <li key={s.id}><Link to={`/merchants/${merchantId}/statements/${s.id}`}>{s.periodFrom} — {s.periodTo}</Link> <Badge>{name(statusName, s.status)}</Badge></li>
        ))}</ul>
      )}
    </Card>
  );
}

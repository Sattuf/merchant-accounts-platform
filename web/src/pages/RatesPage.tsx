import { useState, type FormEvent } from 'react';
import { api, type Quote } from '../lib/api';
import { dateTime, formatAmount } from '../lib/labels';
import { Card, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';

const PAIRS = [['USD', 'TRY'], ['USD', 'SYP'], ['TRY', 'SYP']] as const;

export function RatesPage() {
  const latest = useLoad(() => api.get<Quote[]>('/rates'), []);
  const [pair, setPair] = useState('USD/TRY');
  const history = useLoad(() => api.get<Quote[]>(`/rates/history?pair=${encodeURIComponent(pair)}&limit=50`), [pair]);
  const [buy, setBuy] = useState('');
  const [sell, setSell] = useState('');
  const [correcting, setCorrecting] = useState<Quote | null>(null);
  const action = useAction();

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    const [base, quote] = pair.split('/');
    const ok = await action.run(() => correcting
      ? api.post(`/rates/${correcting.id}/supersede`, { buy, sell })
      : api.post('/rates', { base, quote, buy, sell }));
    if (ok) {
      setBuy(''); setSell(''); setCorrecting(null);
      latest.reload(); history.reload();
    }
  };

  return (
    <div className="stack">
      <Card title="أحدث سعر لكل زوج">
        {!latest.data ? <Loading error={latest.error} /> : (
          <table>
            <thead><tr><th>الزوج</th><th>شراء</th><th>مبيع</th><th>وسطي</th><th>وقت التسعير</th></tr></thead>
            <tbody>{latest.data.map(q => (
              <tr key={q.pair}><td dir="ltr">{q.pair}{q.isDerived && <small className="muted"> (مشتق من الدولار)</small>}</td>
                <td className="num">{formatAmount(q.buy)}</td><td className="num">{formatAmount(q.sell)}</td><td className="num">{formatAmount(q.mid)}</td>
                <td>{dateTime(q.quotedAt)}</td></tr>
            ))}</tbody>
          </table>
        )}
      </Card>
      <Card title={correcting ? `تصحيح تسعيرة ${correcting.pair}` : 'إدخال تسعيرة'}>
        <form className="row wrap" onSubmit={submit}>
          <label>الزوج
            <select value={pair} onChange={e => setPair(e.target.value)} disabled={!!correcting}>
              {PAIRS.map(([b, q]) => <option key={b + q} value={`${b}/${q}`}>{b}/{q}</option>)}
            </select>
          </label>
          <label>شراء<input inputMode="decimal" value={buy} onChange={e => setBuy(e.target.value)} required dir="ltr" /></label>
          <label>مبيع<input inputMode="decimal" value={sell} onChange={e => setSell(e.target.value)} required dir="ltr" /></label>
          <button className="primary" disabled={action.busy}>{correcting ? 'حفظ التصحيح' : 'حفظ'}</button>
          {correcting && <button type="button" onClick={() => setCorrecting(null)}>إلغاء</button>}
        </form>
        <ErrorBox error={action.error} />
        <p className="muted">التسعيرة لا تُعدّل؛ التصحيح ينشئ تسعيرة جديدة ويبقي القديمة في السجل.</p>
      </Card>
      <Card title={`سجل ${pair}`}>
        {!history.data ? <Loading error={history.error} /> : (
          <table>
            <thead><tr><th>وقت التسعير</th><th>شراء</th><th>مبيع</th><th>الحالة</th><th /></tr></thead>
            <tbody>{history.data.map(q => (
              <tr key={q.id} className={q.supersededBy ? 'dim' : ''}>
                <td>{dateTime(q.quotedAt)}</td><td className="num">{formatAmount(q.buy)}</td><td className="num">{formatAmount(q.sell)}</td>
                <td>{q.supersededBy ? 'مستبدلة' : 'فعّالة'}</td>
                <td>{!q.supersededBy && <button className="link" onClick={() => { setCorrecting(q); setBuy(q.buy); setSell(q.sell); }}>تصحيح</button>}</td>
              </tr>
            ))}</tbody>
          </table>
        )}
      </Card>
    </div>
  );
}

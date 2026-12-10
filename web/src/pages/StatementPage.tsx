import { Link, useParams } from 'react-router-dom';
import { api, type Statement } from '../lib/api';
import { currencyName, dateTime, formatAmount, isZero, name, sideName, statusName, typeName } from '../lib/labels';
import { Badge, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';

export function StatementPage() {
  const { m = '', s = '' } = useParams();
  const st = useLoad(() => api.get<Statement>(`/merchants/${m}/statements/${s}`), [m, s]);
  const action = useAction();
  if (!st.data) return <Loading error={st.error} />;
  const { summary } = st.data;

  return (
    <div className="stack statement">
      <div className="row no-print">
        <Link to={`/merchants/${m}/parties/${summary.partyId}`}>← الطرف</Link>
        <span className="spacer" />
        <button onClick={() => window.print()}>طباعة / PDF</button>
        <a className="button" href={`/api/v1/merchants/${m}/statements/${s}/xlsx`} onClick={() => setTimeout(st.reload, 1500)}>Excel</a>
        {summary.status === 'Generated' && <small className="muted">التسليم يُسجَّل بعد تصدير Excel</small>}
        {summary.status === 'Exported' &&
          <button disabled={action.busy} onClick={async () => { if (await action.run(() => api.post(`/merchants/${m}/statements/${s}/delivered`))) st.reload(); }}>تم التسليم</button>}
        {summary.status !== 'Superseded' &&
          <button disabled={action.busy} onClick={async () => { if (await action.run(() => api.post(`/merchants/${m}/statements/${s}/supersede`))) st.reload(); }}>استبدال</button>}
      </div>
      <ErrorBox error={action.error} />
      {st.data.isStale && <div className="warn no-print">تغيّرت الحركات بعد توليد هذا الكشف؛ ولّد كشفاً جديداً للأرقام الحالية.</div>}

      <header className="statement-head">
        <h1>كشف حساب: {st.data.partyName}</h1>
        <p>{st.data.merchantName} · الفترة {summary.periodFrom} — {summary.periodTo} · <Badge>{name(statusName, summary.status)}</Badge></p>
        <p className="muted">ولّد في {dateTime(summary.generatedAt)}</p>
      </header>

      {st.data.sections.length === 0 && <p className="muted">لا حركات في الفترة.</p>}
      {st.data.sections.map(sec => (
        <section key={sec.currency} className="card">
          <h2>{name(currencyName, sec.currency)}</h2>
          <table>
            <thead><tr><th>التاريخ</th><th>النوع</th><th>البيان</th><th>مدين (عليه)</th><th>دائن (له)</th><th>الرصيد</th></tr></thead>
            <tbody>
              <tr className="muted"><td colSpan={5}>رصيد أول المدة</td><td className="num">{formatAmount(sec.openingBalance)}</td></tr>
              {sec.lines.map(l => (
                <tr key={l.transactionId}><td>{l.date}</td><td>{name(typeName, l.type)}</td><td>{l.description}</td>
                  <td className="num">{isZero(l.debit) ? '' : formatAmount(l.debit)}</td>
                  <td className="num">{isZero(l.credit) ? '' : formatAmount(l.credit)}</td>
                  <td className="num">{formatAmount(l.runningBalance)}</td></tr>
              ))}
            </tbody>
            <tfoot><tr><th colSpan={5}>الرصيد الختامي ({sideName(sec.side)})</th><th className="num">{formatAmount(sec.closingBalance)}</th></tr></tfoot>
          </table>
        </section>
      ))}

      {st.data.consolidated && (
        <section className="card">
          <h2>ما يعادل بـ {name(currencyName, st.data.consolidated.currency)} (للاطلاع فقط)</h2>
          <table>
            <thead><tr><th>العملة</th><th>الرصيد</th><th>السعر</th><th>المعادل</th></tr></thead>
            <tbody>{st.data.consolidated.lines.map(l => (
              <tr key={l.currency}><td>{name(currencyName, l.currency)}</td><td className="num">{formatAmount(l.originalBalance)}</td>
                <td className="num">{l.rate ? l.rate.appliedRate : '—'}</td><td className="num">{formatAmount(l.equivalent)}</td></tr>
            ))}</tbody>
            <tfoot><tr><th colSpan={3}>المجموع</th><th className="num">{formatAmount(st.data.consolidated.total)}</th></tr></tfoot>
          </table>
          <p className="muted">{st.data.consolidated.disclaimer}</p>
        </section>
      )}
    </div>
  );
}

import { Link } from 'react-router-dom';
import { api, type DocumentSummary, type Merchant, type Quote } from '../lib/api';
import { formatAmount, name, statusName } from '../lib/labels';
import { Card, Loading, useLoad } from '../lib/ui';

export function HomePage() {
  const rates = useLoad(() => api.get<Quote[]>('/rates'), []);
  const docs = useLoad(() => api.get<DocumentSummary[]>('/documents'), []);
  const merchants = useLoad(() => api.get<Merchant[]>('/merchants'), []);

  const queue = (docs.data ?? []).reduce<Record<string, number>>((acc, d) => ({ ...acc, [d.status]: (acc[d.status] ?? 0) + 1 }), {});

  return (
    <div className="grid">
      <Card title="أحدث الأسعار" actions={<Link to="/rates">إدارة</Link>}>
        {!rates.data ? <Loading error={rates.error} /> : rates.data.length === 0 ? <p className="muted">لا توجد تسعيرات بعد.</p> : (
          <table>
            <thead><tr><th>الزوج</th><th>شراء</th><th>مبيع</th><th>وسطي</th></tr></thead>
            <tbody>{rates.data.map(q => (
              <tr key={q.pair}><td dir="ltr">{q.pair}{q.isDerived && <small className="muted"> (مشتق)</small>}</td>
                <td className="num">{formatAmount(q.buy)}</td><td className="num">{formatAmount(q.sell)}</td><td className="num">{formatAmount(q.mid)}</td></tr>
            ))}</tbody>
          </table>
        )}
      </Card>
      <Card title="طابور المستندات" actions={<Link to="/documents">الكل</Link>}>
        {!docs.data ? <Loading error={docs.error} /> : Object.keys(queue).length === 0 ? <p className="muted">لا توجد مستندات.</p> : (
          <ul className="plain">{Object.entries(queue).map(([s, n]) => (
            <li key={s}><Link to={`/documents?status=${s}`}>{name(statusName, s)}</Link>: <strong>{n}</strong></li>
          ))}</ul>
        )}
      </Card>
      <Card title="التجار" actions={<Link to="/merchants">الكل</Link>}>
        {!merchants.data ? <Loading error={merchants.error} /> : (
          <ul className="plain">{merchants.data.map(m => (
            <li key={m.id}><Link to={`/merchants/${m.id}`}>{m.name}</Link> <small className="muted">({m.partyCount} طرف)</small></li>
          ))}</ul>
        )}
      </Card>
    </div>
  );
}

import { useState, type FormEvent } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { api, type Merchant } from '../lib/api';
import { name, policyName } from '../lib/labels';
import { Card, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';

export function MerchantsPage() {
  const merchants = useLoad(() => api.get<Merchant[]>('/merchants'), []);
  const [newName, setNewName] = useState('');
  const action = useAction();
  const navigate = useNavigate();

  const create = async (e: FormEvent) => {
    e.preventDefault();
    let id = '';
    if (await action.run(async () => { id = (await api.post<Merchant>('/merchants', { name: newName })).id; })) navigate(`/merchants/${id}`);
  };

  return (
    <div className="stack">
      <Card title="التجار">
        {!merchants.data ? <Loading error={merchants.error} /> : merchants.data.length === 0 ? <p className="muted">لا يوجد تجار بعد.</p> : (
          <table>
            <thead><tr><th>الاسم</th><th>الأطراف</th><th>سياسة السعر</th></tr></thead>
            <tbody>{merchants.data.map(m => (
              <tr key={m.id}><td><Link to={`/merchants/${m.id}`}>{m.name}</Link></td><td className="num">{m.partyCount}</td><td>{name(policyName, m.defaultRatePolicy)}</td></tr>
            ))}</tbody>
          </table>
        )}
      </Card>
      <Card title="تاجر جديد">
        <form className="row" onSubmit={create}>
          <input placeholder="اسم التاجر" value={newName} onChange={e => setNewName(e.target.value)} required />
          <button className="primary" disabled={action.busy}>إنشاء</button>
        </form>
        <ErrorBox error={action.error} />
      </Card>
    </div>
  );
}

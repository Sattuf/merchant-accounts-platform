import { useEffect, useState, type FormEvent } from 'react';
import { Link, useParams } from 'react-router-dom';
import { api, type Merchant, type Party } from '../lib/api';
import { currencyName, formatAmount, name, policyName, sideName } from '../lib/labels';
import { Card, ErrorBox, Loading, useAction, useLoad } from '../lib/ui';

const POLICIES = ['Mid', 'Buy', 'Sell', 'ByDirection'];

/** Aliases besides the display name (which is always one of them, for matching). */
const otherNames = (p: Party) => p.aliases.filter(a => a !== p.displayName);

export function MerchantPage() {
  const { m = '' } = useParams();
  const merchant = useLoad(() => api.get<Merchant>(`/merchants/${m}`), [m]);
  const [search, setSearch] = useState('');
  const [query, setQuery] = useState('');
  const parties = useLoad(() => api.get<Party[]>(`/merchants/${m}/parties${query ? `?search=${encodeURIComponent(query)}` : ''}`), [m, query]);

  useEffect(() => {
    const t = setTimeout(() => setQuery(search.trim()), 250);
    return () => clearTimeout(t);
  }, [search]);

  if (!merchant.data) return <Loading error={merchant.error} />;
  return (
    <div className="stack">
      <h1>{merchant.data.name}</h1>
      <Card title="الأطراف" actions={<input type="search" placeholder="بحث بالاسم أو الاسم البديل" value={search} onChange={e => setSearch(e.target.value)} />}>
        {!parties.data ? <Loading error={parties.error} /> : parties.data.length === 0 ? <p className="muted">لا توجد نتائج.</p> : (
          <table>
            <thead><tr><th>الطرف</th><th>الأرصدة (كل عملة وحدها)</th></tr></thead>
            <tbody>{parties.data.map(p => (
              <tr key={p.id}>
                <td><Link to={`/merchants/${m}/parties/${p.id}`}>{p.displayName}</Link>
                  {otherNames(p).length > 0 && <small className="muted"> — {otherNames(p).join('، ')}</small>}</td>
                <td>{p.balances.length === 0 ? <span className="muted">مسدد</span> : p.balances.map(b => (
                  <span key={b.currency} className={`chip ${b.side}`}>{formatAmount(b.balance)} {name(currencyName, b.currency)} {sideName(b.side)}</span>
                ))}</td>
              </tr>
            ))}</tbody>
          </table>
        )}
      </Card>
      <NewParty merchantId={m} onCreated={parties.reload} />
      <Settings merchant={merchant.data} onSaved={merchant.reload} />
    </div>
  );
}

function NewParty({ merchantId, onCreated }: { merchantId: string; onCreated: () => void }) {
  const [displayName, setDisplayName] = useState('');
  const [aliases, setAliases] = useState('');
  const [isCustomer, setIsCustomer] = useState(true);
  const [isSupplier, setIsSupplier] = useState(false);
  const action = useAction();

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    const ok = await action.run(() => api.post(`/merchants/${merchantId}/parties`, {
      displayName, isCustomer, isSupplier, aliases: aliases.split(/[،,]/).map(a => a.trim()).filter(Boolean),
    }));
    if (ok) { setDisplayName(''); setAliases(''); onCreated(); }
  };

  return (
    <Card title="طرف جديد">
      <form className="row wrap" onSubmit={submit}>
        <input placeholder="الاسم" value={displayName} onChange={e => setDisplayName(e.target.value)} required />
        <input placeholder="أسماء بديلة (مفصولة بفاصلة)" value={aliases} onChange={e => setAliases(e.target.value)} />
        <label className="inline"><input type="checkbox" checked={isCustomer} onChange={e => setIsCustomer(e.target.checked)} /> زبون</label>
        <label className="inline"><input type="checkbox" checked={isSupplier} onChange={e => setIsSupplier(e.target.checked)} /> مورّد</label>
        <button className="primary" disabled={action.busy}>إضافة</button>
      </form>
      <ErrorBox error={action.error} />
    </Card>
  );
}

function Settings({ merchant, onSaved }: { merchant: Merchant; onSaved: () => void }) {
  const [form, setForm] = useState({
    name: merchant.name, defaultRatePolicy: merchant.defaultRatePolicy, byDirectionOnReceive: merchant.byDirectionOnReceive,
    byDirectionOnPay: merchant.byDirectionOnPay, defaultStatementDisplayMode: merchant.defaultStatementDisplayMode,
  });
  const action = useAction();
  const set = (k: keyof typeof form) => (e: { target: { value: string } }) => setForm({ ...form, [k]: e.target.value });

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    const { name: n, ...settings } = form;
    if (await action.run(() => api.put(`/merchants/${merchant.id}`, { name: n, settings }))) onSaved();
  };

  return (
    <Card title="إعدادات التاجر">
      <form className="row wrap" onSubmit={submit}>
        <label>الاسم<input value={form.name} onChange={set('name')} required /></label>
        <label>سياسة السعر الافتراضية
          <select value={form.defaultRatePolicy} onChange={set('defaultRatePolicy')}>{POLICIES.map(p => <option key={p} value={p}>{name(policyName, p)}</option>)}</select>
        </label>
        <label>عند القبض من الطرف
          <select value={form.byDirectionOnReceive} onChange={set('byDirectionOnReceive')}><option value="Sell">مبيع</option><option value="Buy">شراء</option></select>
        </label>
        <label>عند الدفع للطرف
          <select value={form.byDirectionOnPay} onChange={set('byDirectionOnPay')}><option value="Buy">شراء</option><option value="Sell">مبيع</option></select>
        </label>
        <label>عرض الكشف
          <select value={form.defaultStatementDisplayMode} onChange={set('defaultStatementDisplayMode')}>
            <option value="PerCurrency">لكل عملة</option><option value="Consolidated">موحّد (للاطلاع)</option>
          </select>
        </label>
        <button className="primary" disabled={action.busy}>حفظ</button>
      </form>
      <ErrorBox error={action.error} />
    </Card>
  );
}

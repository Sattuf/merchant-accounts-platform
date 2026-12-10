import { useState } from 'react';
import { api, type AuditEntry, type Merchant } from '../lib/api';
import { dateTime } from '../lib/labels';
import { Card, Loading, useLoad } from '../lib/ui';

export function AuditPage() {
  const merchants = useLoad(() => api.get<Merchant[]>('/merchants'), []);
  const [merchantId, setMerchantId] = useState('');
  const events = useLoad(() => api.get<AuditEntry[]>(`/audit?limit=200${merchantId ? `&merchantId=${merchantId}` : ''}`), [merchantId]);
  const [open, setOpen] = useState<string | null>(null);

  return (
    <Card title="سجل التدقيق" actions={
      <select value={merchantId} onChange={e => setMerchantId(e.target.value)}>
        <option value="">كل الأحداث</option>{merchants.data?.map(m => <option key={m.id} value={m.id}>{m.name}</option>)}
      </select>}>
      {!events.data ? <Loading error={events.error} /> : (
        <table>
          <thead><tr><th>الوقت</th><th>الحدث</th><th>العنصر</th><th /></tr></thead>
          <tbody>{events.data.map(e => (
            <tr key={e.id}>
              <td>{dateTime(e.occurredAt)}</td><td dir="ltr">{e.eventType}</td><td dir="ltr"><code>{e.aggregateId.slice(0, 8)}</code></td>
              <td>{open === e.id ? <pre dir="ltr">{JSON.stringify(JSON.parse(e.payload), null, 2)}</pre>
                : <button className="link" onClick={() => setOpen(e.id)}>التفاصيل</button>}</td>
            </tr>
          ))}</tbody>
        </table>
      )}
    </Card>
  );
}

import { useState, type FormEvent } from 'react';
import { useUser } from '../App';
import { api, type User } from '../lib/api';
import { Card, ErrorBox, useAction } from '../lib/ui';

export function AccountPage() {
  const { user, setUser } = useUser();
  const [setup, setSetup] = useState<{ secret: string; uri: string } | null>(null);
  const [code, setCode] = useState('');
  const [password, setPassword] = useState('');
  const [current, setCurrent] = useState('');
  const [next, setNext] = useState('');
  const [done, setDone] = useState('');
  const totp = useAction();
  const pass = useAction();

  const enable = async (e: FormEvent) => {
    e.preventDefault();
    await totp.run(async () => { setUser(await api.post<User>('/auth/totp/enable', { code })); setSetup(null); setCode(''); });
  };
  const disable = async (e: FormEvent) => {
    e.preventDefault();
    await totp.run(async () => { setUser(await api.post<User>('/auth/totp/disable', { password })); setPassword(''); });
  };
  const change = async (e: FormEvent) => {
    e.preventDefault();
    if (await pass.run(() => api.post('/auth/password', { current, next }))) { setCurrent(''); setNext(''); setDone('تم تغيير كلمة المرور.'); }
  };

  return (
    <div className="stack">
      <Card title="التحقق بخطوتين">
        {user.totpEnabled ? (
          <form className="row" onSubmit={disable}>
            <span>مفعّل.</span>
            <input type="password" placeholder="كلمة المرور للتعطيل" value={password} onChange={e => setPassword(e.target.value)} required />
            <button className="danger">تعطيل</button>
          </form>
        ) : setup ? (
          <form className="stack" onSubmit={enable}>
            <p>أضف هذا المفتاح إلى تطبيق المصادقة (Google Authenticator أو غيره):</p>
            <code dir="ltr" className="secret">{setup.secret}</code>
            <a href={setup.uri}>فتح في تطبيق المصادقة</a>
            <label>الرمز المكوّن من 6 أرقام<input inputMode="numeric" pattern="[0-9]{6}" value={code} onChange={e => setCode(e.target.value)} required dir="ltr" /></label>
            <button className="primary">تفعيل</button>
          </form>
        ) : (
          <button className="primary" onClick={() => totp.run(async () => setSetup(await api.post('/auth/totp/setup')))}>تفعيل التحقق بخطوتين</button>
        )}
        <ErrorBox error={totp.error} />
      </Card>
      <Card title="تغيير كلمة المرور">
        <form className="row wrap" onSubmit={change}>
          <input type="password" autoComplete="current-password" placeholder="الحالية" value={current} onChange={e => setCurrent(e.target.value)} required />
          <input type="password" autoComplete="new-password" placeholder="الجديدة (12 حرفاً على الأقل)" minLength={12} value={next} onChange={e => setNext(e.target.value)} required />
          <button className="primary">تغيير</button>
        </form>
        <ErrorBox error={pass.error} />
        {done && <p className="ok">{done}</p>}
      </Card>
    </div>
  );
}

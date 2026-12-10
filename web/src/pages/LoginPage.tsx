import { useState, type FormEvent } from 'react';
import { api, ApiError, type User } from '../lib/api';
import { useAction, ErrorBox } from '../lib/ui';

export function LoginPage({ onLogin }: { onLogin: (u: User) => void }) {
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [totp, setTotp] = useState('');
  const [needsTotp, setNeedsTotp] = useState(false);
  const action = useAction();

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    await action.run(async () => {
      try {
        onLogin(await api.post<User>('/auth/login', { email, password, totpCode: totp || null }));
      } catch (err) {
        if (err instanceof ApiError && err.code === 'AUTH.TotpRequired') setNeedsTotp(true);
        throw err;
      }
    });
  };

  return (
    <div className="login">
      <form className="card" onSubmit={submit}>
        <h1>منصة حسابات التجار</h1>
        <label>البريد الإلكتروني<input type="email" autoComplete="username" value={email} onChange={e => setEmail(e.target.value)} required dir="ltr" /></label>
        <label>كلمة المرور<input type="password" autoComplete="current-password" value={password} onChange={e => setPassword(e.target.value)} required dir="ltr" /></label>
        {needsTotp && (
          <label>رمز التحقق<input inputMode="numeric" autoComplete="one-time-code" pattern="[0-9]{6}" value={totp} onChange={e => setTotp(e.target.value)} autoFocus dir="ltr" /></label>
        )}
        <ErrorBox error={action.error} />
        <button className="primary" disabled={action.busy}>دخول</button>
      </form>
    </div>
  );
}

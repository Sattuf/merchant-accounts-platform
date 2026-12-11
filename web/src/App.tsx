import { createContext, useContext, useEffect, useState } from 'react';
import { NavLink, Route, Routes } from 'react-router-dom';
import { api, type User } from './lib/api';
import { LoginPage } from './pages/LoginPage';
import { HomePage } from './pages/HomePage';
import { RatesPage } from './pages/RatesPage';
import { MerchantsPage } from './pages/MerchantsPage';
import { MerchantPage } from './pages/MerchantPage';
import { PartyPage } from './pages/PartyPage';
import { StatementPage } from './pages/StatementPage';
import { DocumentsPage } from './pages/DocumentsPage';
import { DocumentPage } from './pages/DocumentPage';
import { DocumentPrintPage } from './pages/DocumentPrintPage';
import { AuditPage } from './pages/AuditPage';
import { AccountPage } from './pages/AccountPage';

const UserContext = createContext<{ user: User; setUser: (u: User | null) => void } | null>(null);

export function useUser() {
  const ctx = useContext(UserContext);
  if (!ctx) throw new Error('useUser outside the signed-in area');
  return ctx;
}

export function App() {
  const [user, setUser] = useState<User | null | undefined>(undefined);

  useEffect(() => {
    api.get<User>('/auth/me').then(setUser, () => setUser(null));
    const lost = () => setUser(null);
    window.addEventListener('auth:lost', lost);
    return () => window.removeEventListener('auth:lost', lost);
  }, []);

  if (user === undefined) return <p className="muted center">جارٍ التحميل…</p>;
  if (user === null) return <LoginPage onLogin={setUser} />;

  const logout = async () => {
    await api.post('/auth/logout');
    setUser(null);
  };

  return (
    <UserContext.Provider value={{ user, setUser }}>
      <div className="shell">
        <nav className="nav no-print">
          <strong className="brand">حسابات التجار</strong>
          <NavLink to="/" end>الرئيسية</NavLink>
          <NavLink to="/rates">الأسعار</NavLink>
          <NavLink to="/merchants">التجار</NavLink>
          <NavLink to="/documents">المستندات</NavLink>
          <NavLink to="/audit">التدقيق</NavLink>
          <span className="spacer" />
          <NavLink to="/account">{user.displayName}</NavLink>
          <button className="link" onClick={logout}>خروج</button>
        </nav>
        <main className="main">
          <Routes>
            <Route path="/" element={<HomePage />} />
            <Route path="/rates" element={<RatesPage />} />
            <Route path="/merchants" element={<MerchantsPage />} />
            <Route path="/merchants/:m" element={<MerchantPage />} />
            <Route path="/merchants/:m/parties/:p" element={<PartyPage />} />
            <Route path="/merchants/:m/statements/:s" element={<StatementPage />} />
            <Route path="/documents" element={<DocumentsPage />} />
            <Route path="/documents/:d" element={<DocumentPage />} />
            <Route path="/documents/:d/print" element={<DocumentPrintPage />} />
            <Route path="/audit" element={<AuditPage />} />
            <Route path="/account" element={<AccountPage />} />
            <Route path="*" element={<p>الصفحة غير موجودة.</p>} />
          </Routes>
        </main>
      </div>
    </UserContext.Provider>
  );
}

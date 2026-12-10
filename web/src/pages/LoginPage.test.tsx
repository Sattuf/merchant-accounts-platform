import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { LoginPage } from './LoginPage';

describe('LoginPage', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('asks for the TOTP code when the server requires it', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ code: 'AUTH.TotpRequired', title: 'x' }), { status: 401 })));
    const { container } = render(<LoginPage onLogin={() => {}} />);
    fireEvent.change(container.querySelector('input[type=email]')!, { target: { value: 'a@b.test' } });
    fireEvent.change(container.querySelector('input[type=password]')!, { target: { value: 'secret-password' } });
    fireEvent.click(screen.getByRole('button', { name: 'دخول' }));
    await waitFor(() => expect(screen.getByText('رمز التحقق')).toBeTruthy());
    expect(screen.getByRole('alert').textContent).toContain('رمز التحقق');
  });

  it('signs in', async () => {
    const user = { id: '1', email: 'a@b.test', displayName: 'مدير', totpEnabled: false, isPlatformAdmin: true };
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(user), { status: 200 })));
    const onLogin = vi.fn();
    const { container } = render(<LoginPage onLogin={onLogin} />);
    fireEvent.change(container.querySelector('input[type=email]')!, { target: { value: 'a@b.test' } });
    fireEvent.change(container.querySelector('input[type=password]')!, { target: { value: 'secret-password' } });
    fireEvent.click(screen.getByRole('button', { name: 'دخول' }));
    await waitFor(() => expect(onLogin).toHaveBeenCalledWith(user));
  });
});

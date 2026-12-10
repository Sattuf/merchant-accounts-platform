import { api, ApiError } from './api';

function respond(status: number, body?: unknown) {
  // A fresh Response per call: a body can be read only once.
  return vi.fn().mockImplementation(async () => new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }));
}

describe('api client', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('sends the CSRF header and idempotency key on writes', async () => {
    const fetchMock = respond(200, { id: '1' });
    vi.stubGlobal('fetch', fetchMock);
    await api.post('/merchants/1/transactions', { amount: '5' }, 'key-1');
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe('/api/v1/merchants/1/transactions');
    expect(init.headers['X-Requested-With']).toBe('XMLHttpRequest');
    expect(init.headers['Idempotency-Key']).toBe('key-1');
    expect(init.body).toBe('{"amount":"5"}');
  });

  it('does not send the write header on reads', async () => {
    const fetchMock = respond(200, []);
    vi.stubGlobal('fetch', fetchMock);
    await api.get('/rates');
    expect(fetchMock.mock.calls[0][1].headers['X-Requested-With']).toBeUndefined();
  });

  it('raises problem codes as ApiError', async () => {
    vi.stubGlobal('fetch', respond(409, { title: 'Conflict', code: 'L08.KeyReused' }));
    await expect(api.post('/x')).rejects.toMatchObject({ status: 409, code: 'L08.KeyReused' });
    await expect(api.post('/x')).rejects.toBeInstanceOf(ApiError);
  });

  it('signals a lost session on 401', async () => {
    vi.stubGlobal('fetch', respond(401, { code: 'HTTP.401' }));
    const lost = vi.fn();
    window.addEventListener('auth:lost', lost);
    await expect(api.get('/merchants')).rejects.toBeInstanceOf(ApiError);
    expect(lost).toHaveBeenCalled();
    window.removeEventListener('auth:lost', lost);
  });

  it('returns nothing for 204', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(null, { status: 204 })));
    await expect(api.del('/merchants/1/transactions/2')).resolves.toBeUndefined();
  });
});

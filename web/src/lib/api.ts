// Thin client for /api/v1. Every write sends X-Requested-With (CSRF check) and errors arrive as problem+json with a stable code.

export class ApiError extends Error {
  constructor(public status: number, public code: string, message: string) {
    super(message);
  }
}

type Body = unknown;

export function newKey(): string {
  return crypto.randomUUID();
}

async function request<T>(method: string, path: string, body?: Body, opts: { key?: string; form?: FormData } = {}): Promise<T> {
  const headers: Record<string, string> = { Accept: 'application/json' };
  if (method !== 'GET') headers['X-Requested-With'] = 'XMLHttpRequest';
  if (opts.key) headers['Idempotency-Key'] = opts.key;
  let payload: BodyInit | undefined;
  if (opts.form) payload = opts.form;
  else if (body !== undefined) {
    headers['Content-Type'] = 'application/json';
    payload = JSON.stringify(body);
  }
  const res = await fetch(`/api/v1${path}`, { method, headers, body: payload, credentials: 'same-origin' });
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  const data = text ? JSON.parse(text) : undefined;
  if (!res.ok) {
    const code = (data && typeof data === 'object' && 'code' in data ? String(data.code) : '') || `HTTP.${res.status}`;
    const title = data && typeof data === 'object' && 'title' in data ? String(data.title) : res.statusText;
    if (res.status === 401 && code !== 'AUTH.InvalidCredentials' && code !== 'AUTH.TotpRequired') window.dispatchEvent(new Event('auth:lost'));
    throw new ApiError(res.status, code, title);
  }
  return data as T;
}

export const api = {
  get: <T>(path: string) => request<T>('GET', path),
  post: <T>(path: string, body?: Body, key?: string) => request<T>('POST', path, body ?? {}, { key }),
  put: <T>(path: string, body: Body) => request<T>('PUT', path, body),
  del: (path: string) => request<void>('DELETE', path),
  upload: <T>(path: string, form: FormData) => request<T>('POST', path, undefined, { form }),
};

// ───── types mirroring Platform.Application views ─────
export interface User { id: string; email: string; displayName: string; totpEnabled: boolean; isPlatformAdmin: boolean }
export interface Balance { currency: string; balance: string; side: Side }
export type Side = 'OnParty' | 'ForParty' | 'Settled';
export interface Merchant { id: string; name: string; defaultRatePolicy: string; byDirectionOnReceive: string; byDirectionOnPay: string; defaultStatementDisplayMode: string; createdAt: string; partyCount: number }
export interface Party { id: string; displayName: string; isCustomer: boolean; isSupplier: boolean; ratePolicy: string | null; effectiveRatePolicy: string; statementDisplayMode: string | null; aliases: string[]; balances: Balance[] }
export interface Transaction { id: string; partyId: string; type: string; direction: string; amount: string; currency: string; date: string; description: string | null; status: string; origin: string; conversionId: string | null; reversalOfId: string | null; reversedById: string | null; reversalReason: string | null; supportingDocuments: string[]; recordedAt: string; idempotencyKey: string }
export interface RateSnapshot { quoteId: string | null; pair: string; policy: string; appliedRate: string; marketBuy: string | null; marketSell: string | null; isOverride: boolean; isDerived: boolean; quotedAt: string }
export interface Conversion { id: string; kind: string; sourceAmount: string; sourceCurrency: string; targetAmount: string; targetCurrency: string; rate: RateSnapshot | null; relatedPaymentId: string | null; date: string; description: string; status: string }
export interface ConversionPreview { kind: string; sourceAmount: string; sourceCurrency: string; targetAmount: string; targetCurrency: string; rate: RateSnapshot | null; effectivePolicy: string; settlementDirection: string; rateRequired: boolean; description: string | null }
export interface PartyDetail { party: Party; transactions: Transaction[]; conversions: Conversion[] }
export interface Quote { id: string; pair: string; base: string; quote: string; buy: string; sell: string; mid: string; quotedAt: string; source: string; enteredAt: string; supersededBy: string | null; isDerived: boolean }
export interface Movement { transactionId: string; date: string; type: string; direction: string; amount: string; description: string | null; runningBalance: string }
export interface CurrencyBalance { currency: string; opening: string; movements: Movement[]; closing: string; side: Side }
export interface Balances { partyId: string; from: string | null; to: string; currencies: CurrencyBalance[] }
export interface StatementSummary { id: string; partyId: string; periodFrom: string; periodTo: string; displayMode: string; consolidationCurrency: string | null; status: string; generatedAt: string; deliveredAt: string | null; hasExcel: boolean; includedTransactionCount: number }
export interface StatementLine { transactionId: string; date: string; type: string; description: string | null; debit: string; credit: string; runningBalance: string }
export interface StatementSection { currency: string; openingBalance: string; lines: StatementLine[]; closingBalance: string; side: Side }
export interface Consolidated { currency: string; total: string; lines: { currency: string; originalBalance: string; rate: RateSnapshot | null; equivalent: string }[]; disclaimer: string }
export interface Statement { summary: StatementSummary; merchantName: string; partyName: string; sections: StatementSection[]; consolidated: Consolidated | null; isStale: boolean }
export interface DocumentSummary { id: string; merchantId: string | null; status: string; duplicateSuspected: boolean; duplicateOf: string | null; fileName: string; mimeType: string; sizeBytes: number; sha256: string; category: string; documentDate: string | null; receivedAt: string; closingReason: string | null; allowedTransitions: string[] }
export interface Field { path: string; extractedValue: string | null; correctedValue: string | null; approvedValue: string | null; effectiveValue: string | null; riskLevel: string; isConfirmed: boolean; confidence: number | null }
export interface Entry { id: string; partyNameRaw: string | null; matchedPartyId: string | null; matchCandidates: string[]; writtenBalance: string | null; pageNumber: number; lineNumber: number | null; fields: Field[]; resolution: string; resolutionReason: string | null; postedTransactionId: string | null; missingConfirmations: string[] }
export interface Observation { id: string; text: string; probableMeaning: string | null; amount: string | null; currency: string | null; pageNumber: number }
export interface Extraction { id: string; version: number; createdAt: string; entries: Entry[]; observations: Observation[]; unresolvedCount: number; balanceWarnings: { entryId: string; written: string; computed: string; difference: string }[] }
export interface DocumentDetail { document: DocumentSummary; extraction: Extraction | null; runs: ProcessingRun[]; postedTransactions: string[] }
export interface AuditEntry { id: string; merchantId: string | null; eventType: string; aggregateId: string; payload: string; occurredAt: string; actor: string | null }

export interface ProcessingRun {
  id: string; pipelineVersion: string; startedAt: string; completedAt: string | null; succeeded: boolean | null;
  provider: string | null; model: string | null; stages: { stage: string; succeeded: boolean; error: string | null }[];
}

export interface AiStatus { enabled: boolean; autoOnUpload: boolean; providers: string[] }

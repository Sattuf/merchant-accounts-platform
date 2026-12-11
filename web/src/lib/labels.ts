import { ApiError, type Side } from './api';

export const CURRENCIES = ['USD', 'TRY', 'SYP', 'SYP_OLD'] as const;

export const currencyName: Record<string, string> = {
  USD: 'دولار', TRY: 'ليرة تركية', SYP: 'ليرة سورية', SYP_OLD: 'ليرة سورية قديمة', SYP_UNSPECIFIED: 'ليرة سورية (غير محددة)',
};

export const typeName: Record<string, string> = {
  OpeningBalance: 'رصيد افتتاحي', CreditSale: 'بيع آجل', CreditPurchase: 'شراء آجل', PaymentReceived: 'دفعة مقبوضة',
  PaymentMade: 'دفعة مدفوعة', SalesReturn: 'مرتجع مبيعات', PurchaseReturn: 'مرتجع مشتريات', Adjustment: 'تسوية',
  ConversionLeg: 'تحويل عملة', Reversal: 'عكس قيد',
};

/** Types the accountant enters by hand (conversion legs and reversals are made by the system). */
export const ENTRY_TYPES = ['CreditSale', 'CreditPurchase', 'PaymentReceived', 'PaymentMade', 'SalesReturn', 'PurchaseReturn', 'Adjustment', 'OpeningBalance'];

export const statusName: Record<string, string> = {
  Draft: 'مسودة', Posted: 'مرحّل', Reversed: 'معكوس',
  Received: 'مستلم', Unassigned: 'غير مسند', Assigned: 'مسند', Processing: 'قيد المعالجة', Failed: 'فشل', AwaitingReview: 'بانتظار المراجعة',
  InReview: 'قيد المراجعة', Approved: 'معتمد', Rejected: 'مرفوض', Cancelled: 'ملغى', Archived: 'مؤرشف',
  Generated: 'مولّد', Exported: 'مصدّر', Delivered: 'مسلّم', Superseded: 'مستبدل', Pending: 'معلّق', Ignored: 'متجاهل',
};

export const originName: Record<string, string> = { Manual: 'يدوي', Extraction: 'من مستند', Conversion: 'تحويل', Reversal: 'عكس' };

export const policyName: Record<string, string> = { Buy: 'شراء', Sell: 'مبيع', Mid: 'وسطي', ByDirection: 'حسب الاتجاه', Manual: 'يدوي' };

export const fieldName: Record<string, string> = {
  type: 'النوع', direction: 'الاتجاه', amount: 'المبلغ', currency: 'العملة', date: 'التاريخ', description: 'البيان', party: 'الطرف',
};

export function sideName(side: Side): string {
  return side === 'OnParty' ? 'عليه' : side === 'ForParty' ? 'له' : 'مسدد';
}

export function name(map: Record<string, string>, key: string | null | undefined): string {
  return key ? map[key] ?? key : '—';
}

const errorText: Record<string, string> = {
  'AUTH.InvalidCredentials': 'البريد أو كلمة المرور أو الرمز غير صحيح.',
  'AUTH.TotpRequired': 'أدخل رمز التحقق من تطبيق المصادقة.',
  'INPUT.Invalid': 'قيمة غير صالحة في النموذج.',
  NOT_FOUND: 'العنصر غير موجود.',
  'HTTP.429': 'محاولات كثيرة، انتظر دقيقة.',
  'CONV.PaymentAlreadySettled': 'هذه الدفعة مصفّاة مسبقاً بتحويل آخر.',
  'EXT.AiDisabled': 'القراءة الآلية غير مفعّلة: أضف مفتاح Claude أو Gemini في إعدادات الخادم.',
  'L07.ReprocessAfterApproval': 'اعتُمدت سطور من هذا المستند، فلا يُقرأ من جديد. صحّح بالعكس والإدخال اليدوي.',
  'X02.NoMerchant': 'أسند المستند إلى تاجر أولاً.',
};

/** A readable message: known codes in Arabic, otherwise the server's message with its invariant code. */
export function errorMessage(e: unknown): string {
  if (e instanceof ApiError) {
    const known = errorText[e.code] ?? Object.entries(errorText).find(([k]) => e.code.startsWith(k + '.'))?.[1];
    if (known) return known;
    if (e.code.startsWith('L03')) return 'الحركة المرحّلة لا تُعدّل؛ استخدم العكس.';
    if (e.code.startsWith('L04')) return 'هذه الحركة معكوسة مسبقاً.';
    if (e.code.startsWith('L08')) return 'هذا الطلب أُرسل سابقاً بمحتوى مختلف.';
    if (e.code.startsWith('L09')) return 'للطرف رصيد افتتاحي بهذه العملة مسبقاً.';
    return `${e.message} (${e.code})`;
  }
  return e instanceof Error ? e.message : String(e);
}

/** A provider's failure in plain Arabic; the raw text stays available as a tooltip. */
export function readerErrorText(error: string | null): string {
  const e = error ?? '';
  if (/overloaded|high demand|503|UNAVAILABLE/i.test(e)) return 'خوادم المزوّد مشغولة الآن. أعد المحاولة بعد دقيقة أو دقيقتين.';
  if (/429|RESOURCE_EXHAUSTED|quota|rate/i.test(e)) return 'تجاوزت حد الاستخدام المسموح للمفتاح. انتظر قليلاً أو ارفع الحد من حساب المزوّد.';
  if (/401|403|API key|PERMISSION_DENIED|UNAUTHENTICATED/i.test(e)) return 'المفتاح غير صالح أو لا يملك صلاحية. تحقق منه في إعدادات الخادم.';
  if (/No answer within/i.test(e)) return 'لم يصل جواب في الوقت المحدد.';
  if (/declined|refus/i.test(e)) return 'رفض النموذج قراءة هذا المستند.';
  if (/not valid JSON|no text|max_tokens/i.test(e)) return 'وصل جواب غير مكتمل من النموذج.';
  if (/Unsupported file type/i.test(e)) return 'نوع الملف غير مدعوم للقراءة الآلية (الصور PNG/JPEG وملفات PDF فقط).';
  return 'خطأ غير متوقع.';
}

/** Confidence 0..1 as a whole percent; below 0.7 counts as low. */
export function confidenceLabel(c: number | null): { text: string; low: boolean } | null {
  return c === null ? null : { text: `${Math.round(c * 100)}%`, low: c < 0.7 };
}

/** Groups digits for display without changing the exact string value. */
export function formatAmount(value: string): string {
  const negative = value.startsWith('-');
  const [int, frac] = (negative ? value.slice(1) : value).split('.');
  const grouped = int.replace(/\B(?=(\d{3})+(?!\d))/g, ',');
  return (negative ? '-' : '') + grouped + (frac !== undefined ? '.' + frac : '');
}

export function isZero(value: string): boolean {
  return /^-?0(\.0+)?$/.test(value);
}

export function today(): string {
  // Business dates are Damascus days (assumption A2).
  return new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Damascus', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());
}

export function dateTime(value: string): string {
  return new Intl.DateTimeFormat('ar-SY-u-nu-latn', { dateStyle: 'medium', timeStyle: 'short', timeZone: 'Asia/Damascus' }).format(new Date(value));
}

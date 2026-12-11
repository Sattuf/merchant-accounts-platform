import { ApiError } from './api';
import { confidenceLabel, readerErrorText, errorMessage, formatAmount, isZero, sideName } from './labels';

describe('formatAmount', () => {
  it('groups digits without changing decimals', () => {
    expect(formatAmount('1234567.50')).toBe('1,234,567.50');
    expect(formatAmount('-1000')).toBe('-1,000');
    expect(formatAmount('999')).toBe('999');
    expect(formatAmount('0.0001')).toBe('0.0001');
  });
});

describe('isZero', () => {
  it('recognises zero in any scale', () => {
    expect(isZero('0')).toBe(true);
    expect(isZero('0.00')).toBe(true);
    expect(isZero('-0.00')).toBe(true);
    expect(isZero('0.01')).toBe(false);
  });
});

describe('labels', () => {
  it('names balance sides in accountant terms', () => {
    expect(sideName('OnParty')).toBe('عليه');
    expect(sideName('ForParty')).toBe('له');
    expect(sideName('Settled')).toBe('مسدد');
  });

  it('turns invariant codes into readable messages', () => {
    expect(errorMessage(new ApiError(422, 'L03.PostedIsImmutable', 'x'))).toContain('العكس');
    expect(errorMessage(new ApiError(401, 'AUTH.InvalidCredentials', 'x'))).toContain('غير صحيح');
    expect(errorMessage(new ApiError(422, 'C04.Something', 'Server says'))).toBe('Server says (C04.Something)');
  });
});

describe('confidenceLabel', () => {
  it('shows a percent and flags low confidence', () => {
    expect(confidenceLabel(0.95)).toEqual({ text: '95%', low: false });
    expect(confidenceLabel(0.42)).toEqual({ text: '42%', low: true });
    expect(confidenceLabel(null)).toBeNull();
  });
});

describe('readerErrorText', () => {
  it('explains common provider failures in Arabic', () => {
    expect(readerErrorText('ServerError: This model is currently experiencing high demand.')).toContain('مشغولة');
    expect(readerErrorText('ClientError: 429 RESOURCE_EXHAUSTED')).toContain('حد الاستخدام');
    expect(readerErrorText('ClientError: API key not valid')).toContain('المفتاح');
    expect(readerErrorText('something odd')).toBe('خطأ غير متوقع.');
  });
});

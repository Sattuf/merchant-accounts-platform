# 03 — تصميم النظام وقاعدة البيانات

## 1. المتطلبات
**وظيفية:** كل ما في `00-plan.md` (F1–F7).

**غير وظيفية**
| المتطلب | الهدف |
| --- | --- |
| الصحة | صفر فروقات صامتة: كل رصيد = مجموع حركات مرحَّلة، قابل لإعادة الحساب من الصفر |
| التدقيق | كل تغيير حالة يولّد حدثاً محفوظاً بمن وماذا ومتى |
| المتانة | RPO ≤ 24 ساعة (نسخ يومي)، RTO ≤ 4 ساعات، تجربة استعادة شهرية |
| الأداء | كشف طرف لسنة < 300ms؛ ترحيل حركة < 100ms |
| التوفر | ساعات العمل؛ لا حاجة لتوفر عالٍ في النسخة الأولى |
| الخصوصية | عزل صارم بين التجار في كل استعلام (D2) |

## 2. مخطط المكونات

```mermaid
flowchart LR
    subgraph Client
        UI[لوحة المحاسب - Web]
    end
    subgraph Platform.Api
        API[Minimal APIs + Auth]
    end
    subgraph Platform.Application
        UC[حالات الاستخدام]
        IDEM[منع التكرار]
        OUTBOX[ناشر الأحداث]
        WORKER[عامل المعالجة الخلفي]
    end
    subgraph Platform.Domain
        DOM[الجذور + الثوابت + خدمات الدومين]
    end
    subgraph Infrastructure
        EF[(PostgreSQL)]
        FS[(تخزين الملفات)]
        OCR[مزود OCR]
        AI[نموذج AI]
        PDF[مولّد PDF/Excel]
    end
    UI --> API --> UC --> DOM
    UC --> IDEM --> EF
    UC --> EF
    UC --> FS
    WORKER --> OCR
    WORKER --> AI
    WORKER --> UC
    OUTBOX --> EF
    UC --> PDF
```

**تدفق مستند:** رفع ← حساب `Sha256` وحفظ الأصل (لا يتغيّر بعدها، X01) ← `Received` ← إسناد تاجر ← العامل يأخذ `Assigned` ← `ProcessingRun` (OCR ← تصنيف ← استخراج) ← `ExtractionRecord` نسخة جديدة `IsCurrent` ← `AwaitingReview` ← المحاسب يصحّح ويؤكد الحقول الحرجة ← اعتماد كل مسودة يُنشئ `AccountTransaction` مرحَّلة في المعاملة نفسها ← حين تُحسم كل المسودات ← `Approved`.

## 3. تصميم API (الجولة 2)
REST تحت `/api/v1`. كل طلب كتابة يقبل ترويسة `Idempotency-Key` وهي إلزامية للترحيل والاعتماد. التاجر جزء من المسار لعزل البيانات.

| الطريقة | المسار | الوظيفة |
| --- | --- | --- |
| POST | `/merchants` | إنشاء تاجر |
| PATCH | `/merchants/{m}/settings` | السياسة الافتراضية، ربط ByDirection، وضع الكشف |
| POST/GET | `/merchants/{m}/parties` | إنشاء وبحث الأطراف (بالاسم والأسماء البديلة) |
| PUT | `/merchants/{m}/parties/{p}/rate-policy` | سياسة السعر للطرف |
| POST/GET | `/rates` | إدخال تسعيرة / أحدث التسعيرات لكل زوج |
| POST | `/rates/{id}/supersede` | تصحيح تسعيرة |
| POST | `/merchants/{m}/transactions` | إنشاء مسودة حركة |
| POST | `/merchants/{m}/transactions/{t}/post` | ترحيل |
| POST | `/merchants/{m}/transactions/{t}/reverse` | عكس بسبب إلزامي |
| POST | `/merchants/{m}/parties/{p}/opening-balances` | رصيد افتتاحي مع مستند |
| POST | `/merchants/{m}/conversions/preview` | اقتراح سعر (RateResolver) ومبلغ هدف دون حفظ |
| POST | `/merchants/{m}/conversions` | ترحيل تحويل بساقيه |
| GET | `/merchants/{m}/parties/{p}/balances?asOf=` | الأرصدة لكل عملة |
| POST | `/merchants/{m}/parties/{p}/statements` | توليد كشف (فترة، وضع عرض) |
| GET | `/merchants/{m}/statements/{s}/files/{pdf\|xlsx}` | تنزيل |
| POST | `/documents` | رفع مستند (multipart) |
| POST | `/documents/{d}/assign` | إسناد لتاجر |
| GET | `/documents?status=` | طابور المراجعة |
| PATCH | `/documents/{d}/extractions/current/fields/{f}` | تصحيح حقل |
| POST | `/documents/{d}/entries/{e}/approve\|reject\|ignore` | حسم مسودة |

الأخطاء بصيغة `application/problem+json`، و`code` يساوي رمز `DomainError` (مثل `L03.PostedIsImmutable`).

## 4. مخطط قاعدة البيانات
الملف الكامل: [`db/migrations/0001_initial.sql`](../db/migrations/0001_initial.sql). أهم القرارات:

| الجدول | المفتاح | فهارس وقيود مهمة |
| --- | --- | --- |
| `merchants` | `id uuid` | — |
| `parties` | `id` | `(merchant_id, display_name)`؛ `party_aliases (merchant_id, normalized_alias)` |
| `exchange_rate_quotes` | `id` | `CHECK (sell_rate >= buy_rate AND buy_rate > 0)` (C03)؛ `(base, quote, quoted_at DESC)` |
| `account_transactions` | `id` | `CHECK (amount > 0)` (C02)؛ `CHECK (currency <> 'SYP_UNSPECIFIED')` (C04)؛ فريد `(merchant_id, idempotency_key)` (L08)؛ فريد `source_extracted_entry_id` (L07)؛ فريد جزئي للرصيد الافتتاحي المرحَّل (L09)؛ فريد `reversal_of_id` (L04)؛ فهرس `(merchant_id, party_id, currency, transaction_date)` للأرصدة |
| `transaction_documents` | `(transaction_id, document_id)` | — |
| `currency_conversions` | `id` | — |
| `documents` | `id` | فريد `(merchant_id, sha256)` غير مفروض (التكرار علامة لا رفض) بل فهرس عادي للبحث |
| `extraction_records` | `id` | فريد جزئي `(document_id) WHERE is_current` |
| `extracted_fields` | `id` | ثلاث قيم منفصلة (X03) |
| `generated_statements` | `id` | لقطة `jsonb` غير قابلة للتعديل |
| `domain_events` | `id` | Outbox + سجل تدقيق، إلحاقي فقط |

**عدم القابلية للتعديل على مستوى القاعدة:** مشغّل (trigger) يمنع `UPDATE` على أعمدة المال والطرف والتاريخ والاتجاه في حركة `Posted`، ويمنع `DELETE` لأي حركة غير `Draft` (L03، D9). يُسمح فقط بتحديث `status` إلى `Reversed` و`reversed_by_id`.

**العزل بين التجار:** كل جدول مملوك يحمل `merchant_id`، ومفاتيح خارجية مركّبة `(merchant_id, party_id)` تمنع ربط حركة بطرف تاجر آخر على مستوى القاعدة (L01). سياسات Row-Level Security تُفعَّل في الجولة 2 بإعداد `app.merchant_id` لكل اتصال.

## 5. خطة الهجرة
1. `0001_initial.sql`: كل الجداول والقيود والمشغّلات أعلاه (جاهز في هذه الجولة).
2. في الجولة 2: EF Core يُضبط على المخطط الموجود (Database-first للقيود، Code-first للتهيئة)، وكل هجرة لاحقة ملف SQL مرقّم مراجَع، يُطبَّق ضمن معاملة، ولا هجرة تحذف عموداً مالياً.
3. هجرات للأمام فقط؛ التراجع يكون بهجرة جديدة، وقبل كل هجرة على الإنتاج نسخة `pg_dump`.

## 6. نموذج الصلاحيات
- وحدة Identity في Application/Infrastructure: `users`، `merchant_memberships (user_id, merchant_id, role)`.
- الأدوار: `PlatformAdmin` (المحاسب المركزي، كل التجار)، `MerchantOwner`، `MerchantViewer` (للمستقبل: قراءة الكشوف فقط).
- النسخة الأولى: مستخدم `PlatformAdmin` واحد، مصادقة بكلمة مرور قوية + TOTP، كوكي HttpOnly. الدومين يرى `UserId` فقط.
- كل حالة استخدام تتحقق من العضوية قبل تحميل الجذر، وكل استعلام مقيّد بـ `merchant_id`.

## 7. التوسع والموثوقية
- عملية واحدة على VPS (2 vCPU / 4GB) تكفي. العامل الخلفي داخل العملية نفسها (`BackgroundService`) مع طابور في جدول.
- المراقبة: سجلات منظّمة، فحص صحة `/health`، تنبيه عند فشل النسخ الاحتياطي أو تجربة الاستعادة.
- فحص اتساق ليلي: إعادة حساب أرصدة كل الأطراف والتأكد أن كل تحويل له ساقان مرحَّلتان أو معكوستان معاً.

## ما سيُراجع مع النمو
- فصل العامل الخلفي إلى حاوية مستقلة عند معالجة مستندات كثيرة.
- لقطات رصيد شهرية عند تضخّم الحركات.
- RLS إلزامية عند فتح الدخول للتجار.

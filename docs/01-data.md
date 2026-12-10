# 01 — البيانات

## مصادر البيانات
| المصدر | المحتوى | كيف يدخل | الجولة |
| --- | --- | --- | --- |
| إدخال المحاسب | التجار، الأطراف، الحركات اليدوية، الأرصدة الافتتاحية | لوحة المحاسب ← API | 1 (دومين) / 2 |
| سوق دمشق | أسعار شراء ومبيع USD/TRY، USD/SYP، TRY/SYP | إدخال يدوي في جدول مركزي (D5) | 1 / 2 |
| صور الدفاتر والفواتير | مستندات أصلية (صور، PDF) | رفع من اللوحة، ولاحقاً قنوات أخرى (`SourceChannel`) | 1 (دومين) / 3 |
| مزود OCR ونموذج AI | تصنيف، استخراج حقول، صناديق إحاطة، ثقة | واجهات في Application (`IOcrProvider`، `IDocumentClassifier`، `IEntityMatcher`) | 3 |
| مخرجات النظام | كشوف PDF وExcel | توليد من `GeneratedStatement` | 2 |

لا كشط ويب ولا API خارجي للأسعار في النسخة الأولى: السعر يدوي بالقرار D5.

## الكيانات والعلاقات

```mermaid
erDiagram
    MERCHANT ||--o{ PARTY : owns
    MERCHANT ||--o{ ACCOUNT_TRANSACTION : owns
    PARTY ||--o{ ACCOUNT_TRANSACTION : "subject of"
    PARTY ||--o{ PARTY_ALIAS : "known as"
    CURRENCY_CONVERSION ||--|{ ACCOUNT_TRANSACTION : "2 legs"
    ACCOUNT_TRANSACTION |o--o| ACCOUNT_TRANSACTION : "reversal of"
    ACCOUNT_TRANSACTION }o--o{ DOCUMENT : "supported by"
    EXCHANGE_RATE_QUOTE |o--o{ CURRENCY_CONVERSION : "snapshot from"
    MERCHANT ||--o{ DOCUMENT : owns
    DOCUMENT ||--|{ DOCUMENT_PAGE : has
    DOCUMENT_PAGE ||--|{ DOCUMENT_ASSET : has
    DOCUMENT ||--o{ PROCESSING_RUN : "processed by"
    DOCUMENT ||--o{ EXTRACTION_RECORD : "versions"
    EXTRACTION_RECORD ||--o{ EXTRACTED_ENTRY : proposes
    EXTRACTED_ENTRY ||--o{ EXTRACTED_FIELD : has
    EXTRACTION_RECORD ||--o{ OBSERVATION : notes
    EXTRACTED_ENTRY |o--o| ACCOUNT_TRANSACTION : "posted as"
    PARTY ||--o{ GENERATED_STATEMENT : "statement of"
```

الحقول التفصيلية لكل جذر هي كما في وثيقة التصميم المصدر، ومطبّقة حرفياً في `src/Platform.Domain` ومخطط `db/migrations/0001_initial.sql`. الإضافات على المصدر:

| الكيان | إضافة | السبب |
| --- | --- | --- |
| `CurrencyCode` | `SYP_UNSPECIFIED` بعلامة `IsPostable = false` | G4 |
| `MerchantSettings` | `ByDirectionOnReceive`، `ByDirectionOnPay` (Buy/Sell) | G2 |
| `RateSnapshot` | `IsDerived` | الخطة تذكر تعليم اللقطة المشتقة دون حقل لها |
| `CurrencyConversion` | `Status`، `ReversedAt` | لعكس الساقين معاً (L05) |
| `Party` | `Roles` (Customer / Supplier، أو كلاهما) و`StatementDisplayMode?` | مذكوران في المجلدات والكشف دون جدول |

## دورة حياة المستند (افتراض G3 — يحتاج مراجعتك)

```mermaid
stateDiagram-v2
    [*] --> Received
    Received --> Unassigned
    Received --> Assigned
    Received --> Cancelled
    Unassigned --> Assigned
    Unassigned --> Cancelled
    Assigned --> Processing
    Assigned --> Cancelled
    Processing --> AwaitingReview
    Processing --> Failed
    Failed --> Processing
    Failed --> Cancelled
    AwaitingReview --> InReview
    AwaitingReview --> Processing
    InReview --> AwaitingReview
    InReview --> Processing
    InReview --> Approved
    InReview --> Rejected
    Approved --> [*]
    Rejected --> [*]
    Cancelled --> [*]
```

الحالات العشر: `Received`، `Unassigned`، `Assigned`، `Processing`، `Failed`، `AwaitingReview`، `InReview`، `Approved`، `Rejected`، `Cancelled`.
- `Processing` لا تُدخل إلا بتاجر مُسنَد (X02).
- `Approved` تتطلب حسم كل `ExtractedEntry` وغياب علامة `DuplicateSuspected`.

## الحجم المتوقع
| البند | تقدير السنة الأولى |
| --- | --- |
| التجار | 10–50 |
| الأطراف لكل تاجر | 50–500 |
| الحركات | ~200 ألف سنوياً في الحد الأعلى (50 تاجراً × 300 حركة شهرياً × 12) |
| المستندات | ~30 ألف صفحة، 1–3 ميغابايت للأصل، أي 30–90 غيغابايت تخزين ملفات |
| التسعيرات | بضع عشرات يومياً |

الحجم صغير لـ PostgreSQL. حساب الرصيد بالتجميع المباشر مع فهرس `(merchant_id, party_id, currency, transaction_date)` كافٍ دون أرصدة مخزّنة. التخزين الأثقل هو الصور، وهو خارج القاعدة (`StorageKey`).

---

## إضافات الجولة 2

### مصادر جديدة
| المصدر | المحتوى | كيف يدخل |
| --- | --- | --- |
| ملفات المستندات | الأصل كما رُفع | `FileStorage` (مجلد محلي، مفتاح = `documents/{yyyy}/{MM}/{id}{ext}`)، لا يُستبدل أبداً |
| ملفات الكشوف | Excel المولّد | `statements/{merchant}/{id}.xlsx` |
| إعدادات التشغيل | خانات `SYP`، المنطقة الزمنية، مسار الملفات، المدير الأول | متغيرات البيئة / `appsettings.json` |

### جداول جديدة (`db/migrations/0002_identity.sql`)
| الجدول | الحقول | ملاحظة |
| --- | --- | --- |
| `users` | `id`، `email` (فريد، بلا حساسية حالة)، `display_name`، `password_hash`، `totp_secret?`، `is_active`، `created_at`، `last_login_at?` | كلمة المرور بـ PBKDF2 (ASP.NET Core Identity hasher) |
| `merchant_memberships` | `user_id`، `merchant_id`، `role` | للمستقبل (`MerchantOwner`، `MerchantViewer`)؛ `PlatformAdmin` علم على المستخدم |
| `schema_migrations` | `version`، `applied_at` | يطبّق المشغّل الهجرات الناقصة بالترتيب عند الإقلاع، كل هجرة في معاملتها |

### نموذج القراءة
الأرصدة تُحسب عند الطلب من الحركات (`BalanceCalculator`)؛ قائمة الأطراف تعرض الرصيد لكل عملة باستعلام تجميعي على الفهرس `ix_tx_balance`.

# تصميم طبقة الدومين – منصة حسابات التجار

Dec 10, 2026 · @sat

## القرارات المثبتة والافتراضات

طبقة الدومين تمثّل نظام ذمم (مدينون ودائنون) متعدد العملات ومتعدد التجار. المحاسب المركزي يعتمد كل حركة، والذكاء الاصطناعي يقترح فقط.

| # | القرار | الأثر على الدومين |
| --- | --- | --- |
| D1 | النسخة الأولى: حسابات التجار مع عملائهم ومورديهم، ديون ودفعات وكشوف حساب | لا مخزون، لا قيد مزدوج، لا ضرائب في الدومين الآن |
| D2 | متعدد التجار والأدوار من اليوم الأول، والتشغيل بحساب المدير فقط | كل كيان مملوك يحمل `MerchantId`؛ العضويات والأدوار في وحدة Identity |
| D3 | العملات: دولار، ليرة تركية، ليرة سورية جديدة، ليرة سورية قديمة | الرصيد لكل طرف ولكل عملة؛ لا رصيد موحّد مخزّن |
| D4 | التصفية بين العملات بسعر سوق دمشق المحلي، والسعر يُجمَّد ويُذكر | حركة تحويل صريحة بساقين وتحمل لقطة السعر |
| D5 | سعر موحّد لكل النظام (سوق دمشق)، شراء ومبيع | جدول تسعيرات مركزي غير مملوك لتاجر |
| D6 | سياسة السعر لكل عميل من اللوحة، وافتراضيها من التاجر | شراء / مبيع / متوسط / حسب الاتجاه / يدوي |
| D7 | العرض الموحّد في الكشف خيار تصدير فقط | لا يكتب أي حركة؛ معادل تقريبي بسعر وتاريخ معلنين |
| D8 | المستند دليل ثابت، ونتيجة AI مسودة، والحركة المعتمدة هي الحقيقة | ثلاث طبقات بيانات منفصلة: مستند، استخراج، حركة |
| D9 | الحركة المعتمدة لا تُعدَّل ولا تُحذف | التصحيح بحركة عكسية أو تسوية موثقة |

**قرار معتمد (D10):** بدء حسابات التاجر برصيد افتتاحي لكل طرف ولكل عملة، مأخوذ من آخر صفحة في دفتره ومربوط بصورتها. الأرشيف القديم يُفرَّغ لاحقاً كمرجع لا يغيّر الأرصدة.

**قرار معتمد (D11):** التشغيل محلياً بـ Docker Compose أولاً، ثم الانتقال إلى VPS قبل الاعتماد على النظام لبيانات تجار حقيقية بشكل مستمر. نسخ احتياطي يومي مشفّر خارج الجهاز من اليوم الأول، مع تجربة استعادة دورية.

## وحدات الدومين وحدودها

الدومين مقسّم إلى ثماني وحدات. لا تشير وحدة إلى كيانات وحدة أخرى بمراجع كائنات، بل بمعرّفات قوية النوع فقط (`PartyId` لا `Party`).

| الوحدة | المسؤولية | الجذور (Aggregate Roots) | تعتمد على |
| --- | --- | --- | --- |
| SharedKernel | الأنواع المشتركة: Money، المعرّفات، الأخطاء، الأحداث | — | — |
| Tenancy | التاجر وإعداداته الافتراضية | Merchant | SharedKernel |
| Parties | العملاء والموردون وأسماؤهم البديلة وسياسة السعر | Party | Tenancy |
| Currency | العملات والتسعيرات وحلّ سياسة السعر | ExchangeRateQuote | SharedKernel |
| Ledger | الحركات والتصفية بين العملات والعكس والرصيد الافتتاحي | AccountTransaction، CurrencyConversion | Parties، Currency |
| Documents | المستند الأصلي وصفحاته وأصوله ودورة معالجته | Document، ProcessingRun | Tenancy |
| Extraction | نتائج الاستخراج ونسخها والحقول والمراجعة | ExtractionRecord | Documents |
| Statements | كشوف الحساب المولّدة ولقطاتها وتسليمها | GeneratedStatement | Ledger |

**خارج الدومين في النسخة الأولى:** المنتجات والمخزون، القيد المزدوج، الضرائب. ووحدة Identity (المستخدمون، الأدوار، `MerchantMemberships`) مصمّمة الآن لكنها وحدة تقنية في Application/Infrastructure، والدومين يرى منها `UserId` فقط.

**قاعدة الأطراف:** الشخص نفسه عند تاجرين مختلفين هو سجلّان `Party` منفصلان. لا مشاركة لأي بيانات بين التجار.

## Value Objects

كل قيمة لها معنى تجاري تُمثَّل بنوع غير قابل للتغيير يتحقق من نفسه عند الإنشاء. لا `decimal` عارٍ ولا `Guid` عارٍ في واجهات الدومين.

| النوع | المكوّنات | القواعد |
| --- | --- | --- |
| `MerchantId`، `PartyId`، `TransactionId`… | `Guid` (UUID v7 لترتيب زمني) | لا يُقبل `Guid.Empty`؛ كل كيان له نوع معرّف خاص به |
| `CurrencyCode` | رمز من سجل العملات | قيم مغلقة: `USD`، `TRY`، `SYP` (الجديدة)، `SYP_OLD` |
| `Money` | `decimal Amount` + `CurrencyCode` | الجمع والطرح لعملة واحدة فقط وإلا خطأ؛ المبلغ لا يكون سالباً، والاتجاه يحمله `EntryDirection` |
| `EntryDirection` | `Debit` / `Credit` | `Debit` = الطرف مدين للتاجر (عليه)، `Credit` = التاجر مدين للطرف (له) |
| `SignedBalance` | `decimal` + `CurrencyCode` | ناتج حساب فقط، موجب = على الطرف، سالب = له؛ لا يُخزَّن كحقيقة |
| `CurrencyPair` | `Base` + `Quote` | السعر دائماً = كم وحدة من `Quote` مقابل وحدة واحدة من `Base` (مثلاً USD/TRY = 34.10) |
| `RateSnapshot` | `QuoteId?`، `Pair`، `Policy`، `AppliedRate`، `MarketBuy`، `MarketSell`، `IsOverride`، `QuotedAt` | يُنسخ داخل الحركة عند الاعتماد ولا يتغيّر بعدها |
| `BusinessDate` | `DateOnly` | تاريخ الحركة كما في الورقة؛ منفصل عن `RecordedAt` و`ApprovedAt` (`DateTimeOffset` UTC) |
| `PageReference` | `DocumentId` + `PageNumber` + `LineNumber?` | رقم الصفحة يبدأ من 1 |
| `BoundingBox` | `X`، `Y`، `Width`، `Height` كنسب من 0 إلى 1 | نسبة إلى أبعاد صورة الصفحة الأصلية بعد تطبيق التدوير المسجَّل |
| `Confidence` | `decimal` من 0 إلى 1 + `Source` (Model / Ocr / Rule) | إشارة للمراجعة فقط، لا تمنح اعتماداً أبداً |
| `Sha256Hash` | 64 حرفاً سداسياً بأحرف صغيرة | يُحسب من الملف الأصلي قبل أي معالجة |
| `IdempotencyKey` | نص حتى 128 حرفاً | فريد لكل عملية اعتماد أو ترحيل |

**الدقة والتقريب:**

- المبالغ `decimal` في C# و`numeric(19,4)` في PostgreSQL. الأسعار `numeric(20,8)`.
- سجل العملات يحدد خانات كل عملة: `USD` و`TRY` خانتان، `SYP_OLD` صفر. خانات `SYP` الجديدة تُضبط من الإعدادات (سؤال مفتوح بسيط).
- التقريب يحدث في موضع واحد فقط: ناتج التحويل بين العملات، بقاعدة `MidpointRounding.AwayFromZero` على خانات العملة الهدف.
- فرق التقريب لا يضيع: يظهر في حركة التحويل نفسها لأن مبلغ الساقين يُحفظ كما هو بعد التقريب.

## العملات وأسعار الصرف

السعر يُدخَل يدوياً من سوق دمشق في جدول مركزي واحد، ويُختار منه حسب سياسة كل عميل، ثم يُجمَّد داخل الحركة. تغيير سعر لاحق لا يمسّ أي حركة معتمدة.

### ExchangeRateQuote (جذر، غير مملوك لتاجر)

| الحقل | النوع | ملاحظة |
| --- | --- | --- |
| Id | `RateQuoteId` |  |
| Pair | `CurrencyPair` | USD/TRY، USD/SYP، TRY/SYP |
| BuyRate | `decimal` | سعر الشراء |
| SellRate | `decimal` | سعر المبيع، يجب أن يكون ≥ BuyRate |
| QuotedAt | `DateTimeOffset` | وقت السعر في السوق، قد يتكرر خلال اليوم |
| Source | `RateSource` | `DamascusMarket` افتراضياً، قابل للتوسع |
| EnteredBy | `UserId` |  |
| SupersededBy | `RateQuoteId?` | التصحيح يُنشئ تسعيرة جديدة، والقديمة تبقى للتاريخ |

الزوج TRY/SYP يُدخَل مباشرة إن سعّره السوق. إن لم يُدخَل، يُشتقّ من الزوجين الآخرين، وتُعلَّم اللقطة بأنها مشتقة.

### RatePolicy

| القيمة | السعر المطبَّق |
| --- | --- |
| `Buy` | سعر الشراء |
| `Sell` | سعر المبيع |
| `Mid` | (شراء + مبيع) ÷ 2، يُحسب ولا يُخزَّن |
| `ByDirection` | سعر عند القبض من الطرف وسعر عند الدفع له، والربط (شراء أو مبيع لكل اتجاه) يُضبط في إعداد التاجر لأن العرف يختلف |
| `Manual` | لا اقتراح؛ يجب إدخال السعر في كل تصفية |

سياسة العميل `Party.RatePolicy` قابلة للفراغ، وعندها تُستخدم `Merchant.DefaultRatePolicy`. تغيير السياسة يسري على الحركات الجديدة فقط.

### الليرة السورية القديمة والجديدة

- `SYP_OLD` و`SYP` عملتان منفصلتان، والتحويل بينهما ثابت: 100 قديمة = 1 جديدة.
- هذا التحويل نوعه `Redenomination`، لا يستخدم أي تسعيرة سوق ولا سياسة سعر.
- مبلغ سوري في مستند لا يحدد نوعه يُستخرج بعملة `SYP_UNSPECIFIED` مؤقتة. لا يمكن اعتماد أي حركة بها قبل أن يختار المحاسب `SYP` أو `SYP_OLD`.
- رصيد `SYP_OLD` لعميل يمكن نقله إلى `SYP` بحركة تحويل واحدة، فيظهر في الكشف بوضوح.

## الحركات المالية (Ledger)

الحركة هي السجل الوحيد الذي يغيّر الرصيد. الرصيد = مجموع (Debit) − مجموع (Credit) للحركات المرحَّلة، لكل طرف ولكل عملة.

### AccountTransaction (جذر)

| الحقل | النوع | ملاحظة |
| --- | --- | --- |
| Id ، MerchantId، PartyId | معرّفات | الطرف يجب أن يتبع التاجر نفسه |
| Type | `TransactionType` | الجدول التالي |
| Direction | `EntryDirection` | مفروض من النوع أو مختار صراحة |
| Amount | `Money` | موجب دائماً |
| TransactionDate | `BusinessDate` | تاريخ الورقة |
| Description | `string?` |  |
| Lines | `TransactionLine[]` | اختياري: وصف، كمية، وحدة، سعر، إجمالي، بلا كتالوج منتجات |
| Status | `Draft` / `Posted` / `Reversed` |  |
| Origin | `Manual` / `Extraction` / `Conversion` / `Reversal` |  |
| SourceExtractedEntryId | `Guid?` | فريد: المسودة المستخرجة تُرحَّل مرة واحدة |
| ConversionId | `Guid?` | يربط ساقي التحويل |
| ReversalOfId / ReversedById | `Guid?` |  |
| SupportingDocuments | `DocumentId[]` | عدة مستندات قد تدعم حركة واحدة |
| RecordedAt، RecordedBy، PostedAt، PostedBy | أوقات ومستخدمون |  |
| IdempotencyKey | `IdempotencyKey` | فريد ضمن التاجر |

### أنواع الحركة واتجاهها

| النوع | المعنى | الاتجاه |
| --- | --- | --- |
| `OpeningBalance` | رصيد افتتاحي من الدفتر | يُختار (عليه أو له) |
| `CreditSale` | بيع بالدين | Debit |
| `CreditPurchase` | شراء بالدين | Credit |
| `PaymentReceived` | قبض من الطرف | Credit |
| `PaymentMade` | دفع للطرف | Debit |
| `SalesReturn` | مرتجع مبيعات | Credit |
| `PurchaseReturn` | مرتجع مشتريات | Debit |
| `Adjustment` | تسوية أو خصم موثق | يُختار، والوصف إلزامي |
| `ConversionLeg` | ساق تحويل بين عملتين | يُنشأ من `CurrencyConversion` فقط |
| `Reversal` | عكس حركة مرحَّلة | عكس اتجاه الأصلية |

### CurrencyConversion (جذر)

مثال: على أحمد 100$، ودفع 3,410 ل.ت بسعر 34.10.

1. `PaymentReceived` — 3,410 TRY، Credit. رصيد TRY يصبح −3,410.
2. `ConversionLeg` — 3,410 TRY، Debit. رصيد TRY يعود إلى 0.
3. `ConversionLeg` — 100 USD، Credit. رصيد USD ينزل من 100 إلى 0.

- التحويل يحمل: الطرف، المبلغ المصدر، المبلغ الهدف، `RateSnapshot`، نوعه (`Market` أو `Redenomination`)، ومعرّف الدفعة المرتبطة إن وُجدت.
- الساقان يُرحَّلان معاً أو لا يُرحَّل أي منهما، ويُعكَسان معاً.
- الكشف يعرض الدفعة وسطر التحويل مع السعر: "سُدِّد 100$ بـ 3,410 ل.ت بسعر 34.10 بتاريخ 10/12/2026".
- التحويل ممكن أيضاً بدون دفعة، مثل نقل رصيد من عملة إلى أخرى باتفاق الطرفين.

### التصحيح والعكس

- الحركة `Draft` تُعدَّل وتُحذف بحرية.
- الحركة `Posted` لا تُعدَّل. تُعكَس بحركة `Reversal` بسبب إلزامي، ثم تُسجَّل الحركة الصحيحة من جديد.
- العكس يأخذ تاريخ اليوم افتراضياً، لأن كشفاً أُرسل سابقاً لا يجب أن يتغيّر بأثر رجعي.

### الرصيد الافتتاحي

حركة `OpeningBalance` واحدة لكل طرف ولكل عملة، بتاريخ بدء العمل مع التاجر، ومربوطة بصورة الصفحة التي أُخذ منها الرصيد. لا تُقبل حركة بتاريخ أقدم منها لنفس الطرف والعملة.

## المستندات والاستخراج وآلة الحالات

المستند الوارد له دورة حياة خاصة به تنتهي عند الاعتماد أو الرفض، منفصلة عن دورة كشف الحساب.

&#91;embedded content: دورة حياة المستند · 10 حالات\]

المستند يصبح `Approved` عندما تُحسم كل سطوره المستخرجة (اعتماد أو رفض أو تجاهل)، حتى لو رُفض بعضها. `DuplicateSuspected` علامة على المستند وليست حالة، تمنع الاعتماد حتى يحسمها المحاسب.

### Document (جذر)

| الحقل | ملاحظة |
| --- | --- |
| MerchantId | قابل للفراغ في `Received` و`Unassigned` فقط |
| OriginalFile | `StorageKey`، `MimeType`، `SizeBytes`، `Sha256Hash`، `OriginalFileName` |
| Classification | `DocumentCategory` + ثقة + من صنّفه (النموذج أو المحاسب) |
| Status وFlags | الحالة + `DuplicateSuspected` |
| Pages | `DocumentPage`: رقم، أبعاد، تدوير، الأصل الأصلي والمعالَج |
| Assets | `Original`، `Deskewed`، `Enhanced`، `Cropped`، `Thumbnail` |
| DocumentDate، ReceivedAt، SourceChannel، UploadedBy | تاريخ الورقة منفصل عن وقت الاستلام |

`DocumentCategory`: `LedgerPage`، `SalesInvoice`، `PurchaseInvoice`، `PaymentReceipt`، `AccountSummary`، `HandwrittenNote`، `Other`، `Unknown`.

### ProcessingRun وExtractionRecord

- `ProcessingRun`: كل محاولة معالجة، مع إصدار خط المعالجة ومزود OCR والنموذج وإصدار التعليمات، وحالة كل مرحلة وخطئها.
- `ExtractionRecord`: نتيجة تشغيل واحد، برقم نسخة يتزايد، ولا تُحذف النسخ السابقة. نسخة واحدة فقط في المستند معلّمة `IsCurrent`.
- `ExtractedEntry`: حركة مقترحة بـ `PartyNameRaw`، `MatchedPartyId?`، نوع، اتجاه، تاريخ، مبلغ، عملة، `WrittenBalance?`، `PageReference`، و`PostedTransactionId?` بعد الترحيل.
- `ExtractedField`: لكل حقل `FieldPath` وثلاث قيم منفصلة — `ExtractedValue` و`CorrectedValue` و`ApprovedValue` — مع `BoundingBox` و`Confidence` و`RiskLevel` والمراجع والوقت.
- `Observation`: نص غير مؤكد من الملاحظات، مع معنى محتمل ومبلغ اختياري، ولا يُرحَّل أبداً.

**خطورة الحقول:** `High` للمبلغ والعملة والاتجاه والطرف، `Medium` للتاريخ والنوع، `Low` للوصف. حقل `High` يجب تأكيده من المحاسب قبل الاعتماد مهما كانت الثقة.

## كشوف الحساب والتصدير

الكشف المولّد لقطة ثابتة: ما أُرسل للتاجر يبقى محفوظاً كما هو حتى لو عُكست حركات لاحقاً.

### GeneratedStatement (جذر)

| الحقل | ملاحظة |
| --- | --- |
| MerchantId، PartyId | كشف طرف واحد؛ الكشف الشامل لكل الأطراف نوع منفصل لاحقاً |
| PeriodFrom، PeriodTo | `BusinessDate` |
| DisplayMode | `PerCurrency` أو `Consolidated` |
| ConsolidationCurrency، ConsolidationRate | فقط في `Consolidated`، مع تاريخ السعر |
| Snapshot | الأرصدة السابقة والحركات والأرصدة النهائية لكل عملة لحظة التوليد |
| LastTransactionIdIncluded | لمعرفة ما إذا أصبح الكشف قديماً |
| Files | مراجع PDF وExcel في التخزين |
| Status | `Generated` → `Exported` → `Delivered`، أو `Superseded` |

### العرض الموحّد

- يحوّل أرصدة كل عملة إلى عملة العرض بالسعر المختار، للعرض فقط.
- يظهر في الملف دائماً: الأرصدة الأصلية بعملاتها، السعر وتاريخه، وعبارة "معادل تقريبي لا يغيّر الأرصدة المسجلة".
- الافتراضي: `Party.StatementDisplayMode` ثم `Merchant.DefaultStatementDisplayMode`، والمحاسب يغيّره قبل كل تصدير.

حالتا `Exported` و`Delivered` تخصّان الكشف هنا، لا المستند الوارد.

## Domain Services وDomain Events

خدمات الدومين دوال نقية بلا قاعدة بيانات ولا شبكة، لذلك تُختبر بالكامل بـ Unit Tests.

| الخدمة | المدخل | المخرج |
| --- | --- | --- |
| `BalanceCalculator` | حركات مرحَّلة + فترة | رصيد سابق، حركات، رصيد نهائي، لكل عملة |
| `RateResolver` | تسعيرة + سياسة الطرف/التاجر + اتجاه العملية | `RateSnapshot` مقترح |
| `ConversionCalculator` | مبلغ + لقطة سعر + سجل العملات | المبلغ الهدف مقرّباً |
| `WrittenBalanceChecker` | مسودات دفتر + رصيد محسوب | فروقات بين الرصيد المكتوب والمحسوب (تحذير لا تصحيح) |
| `InvoiceArithmeticValidator` | سطور + إجماليات مكتوبة | كمية × سعر = إجمالي السطر، ومجموع السطور مقابل الإجمالي |
| `DocumentStateMachine` | حالة حالية + انتقال مطلوب | قبول أو خطأ `InvalidTransition` |

مطابقة الأطراف (`IEntityMatcher`) وOCR والتصنيف واجهات في Application، لا في الدومين، لأنها تعتمد على مزودين خارجيين.

**أحداث الدومين** (تُنشر بعد حفظ المعاملة، وتغذّي سجل التدقيق):

- `MerchantCreated`، `PartyCreated`، `PartyRatePolicyChanged`
- `RateQuoteEntered`، `RateQuoteSuperseded`
- `TransactionPosted`، `TransactionReversed`، `CurrencyConversionPosted`
- `DocumentReceived`، `DocumentAssigned`، `DocumentStatusChanged`، `DuplicateSuspected`
- `ExtractionCompleted`، `ExtractedFieldCorrected`، `ExtractedEntryApproved`، `ExtractedEntryRejected`
- `StatementGenerated`، `StatementDelivered`

## الثوابت (Invariants)

كل ثابت هنا يقابله اختبار وحدة واحد على الأقل بالمعرّف نفسه (مثلاً `INV_L03_PostedIsImmutable`).

**المال والعملات**

1. C01 — لا جمع أو مقارنة بين مبلغين بعملتين مختلفتين.
2. C02 — المبلغ في أي حركة أكبر من صفر، والاتجاه منفصل عنه.
3. C03 — التسعيرة: المبيع ≥ الشراء > 0.
4. C04 — لا تُرحَّل حركة بعملة `SYP_UNSPECIFIED`.
5. C05 — تحويل `Redenomination` نسبته 100:1 دائماً ولا يقبل سعراً آخر.

**الحركات**

1. L01 — الطرف والحركة والمستند الداعم كلهم للتاجر نفسه.
2. L02 — اتجاه الحركة يطابق نوعها حسب جدول الأنواع.
3. L03 — الحركة `Posted` لا يتغيّر فيها مبلغ ولا عملة ولا تاريخ ولا طرف ولا اتجاه.
4. L04 — الحركة تُعكَس مرة واحدة فقط، وحركة العكس نفسها لا تُعكَس.
5. L05 — ساقا التحويل باتجاهين متعاكسين وعملتين مختلفتين، ويُرحَّلان ويُعكَسان معاً.
6. L06 — المبلغ الهدف في التحويل = تقريب(المصدر × السعر أو ÷ السعر حسب اتجاه الزوج).
7. L07 — المسودة المستخرجة تُرحَّل مرة واحدة؛ إعادة المعالجة لا تُنشئ حركة مكررة.
8. L08 — مفتاح منع التكرار نفسه يُرجع النتيجة الأولى ولا يرحّل مرة ثانية.
9. L09 — لا حركة بتاريخ أقدم من الرصيد الافتتاحي لنفس الطرف والعملة، ورصيد افتتاحي واحد فقط لكليهما.

**المستندات والاستخراج**

1. X01 — الملف الأصلي وبصمته لا يتغيّران بعد الاستلام.
2. X02 — لا معالجة لمستند بلا تاجر مُسنَد.
3. X03 — القيمة المستخرجة لا تُكتب فوقها؛ التصحيح في حقل منفصل مع المراجع والوقت.
4. X04 — لا اعتماد لمسودة فيها حقل مالي (مبلغ، عملة، اتجاه، طرف) غير مؤكد، مهما كانت الثقة.
5. X05 — لا ربط تلقائي بطرف عند وجود أكثر من مرشح.
6. X06 — الملاحظات (Observations) لا تتحول إلى حركة إلا بإنشاء مسودة يدوياً من المحاسب.
7. X07 — أي انتقال حالة غير موجود في جدول الانتقالات يُرفض.

## هيكل المجلدات والخطوة التالية

مشروع `Platform.Domain` بلا أي اعتمادية خارجية (لا EF Core، لا MediatR). اختبار معماري يفشل إن أُضيفت أي حزمة.

```text
Platform.Domain/
├── SharedKernel/   Entity, AggregateRoot, IDomainEvent, DomainError, Money, CurrencyCode, StronglyTypedId
├── Tenancy/        Merchant, MerchantSettings
├── Parties/        Party, PartyRole, PartyAlias
├── Currency/       ExchangeRateQuote, CurrencyPair, RatePolicy, RateSnapshot, RateResolver, CurrencyRegistry
├── Ledger/         AccountTransaction, TransactionType, EntryDirection, TransactionLine,
│                   CurrencyConversion, ConversionCalculator, BalanceCalculator
├── Documents/      Document, DocumentPage, DocumentAsset, DocumentStatus, DocumentStateMachine, ProcessingRun
├── Extraction/     ExtractionRecord, ExtractedEntry, ExtractedField, ExtractedInvoiceItem, Observation
└── Statements/     GeneratedStatement, StatementSnapshot, StatementDisplayMode

Platform.Domain.Tests/   اختبار لكل ثابت + اختبارات معمارية
```

**ترتيب التنفيذ المقترح للدومين:**

1. SharedKernel وMoney وسجل العملات.
2. Tenancy وParties.
3. Ledger مع `BalanceCalculator`، وهنا نستطيع إصدار كشف من حركات يدوية.
4. Currency و`CurrencyConversion`.
5. Statements.
6. Documents ثم Extraction.

**أسئلة مفتوحة (واحد في كل مرة):**

- [ ] البدء برصيد افتتاحي مع تفريغ الأرشيف لاحقاً كمرجع (معتمد، D10).
- [ ] خانات الليرة السورية الجديدة في التعامل الفعلي (صحيحة أم بكسور).
- [ ] العرف في `ByDirection`: أي سعر عند القبض وأيه عند الدفع.

بقية الطبقات: Application · Infrastructure · API

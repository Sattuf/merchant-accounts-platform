# منصة حسابات التجار — طبقة الدومين

نظام ذمم (مدينون ودائنون) متعدد العملات ومتعدد التجار. المحاسب المركزي يعتمد كل حركة، والذكاء الاصطناعي يقترح فقط.
هذه الجولة تبني **طبقة الدومين** كاملة مع اختبار لكل ثابت تجاري، ومخطط PostgreSQL جاهزاً للجولة التالية.

## المتطلبات
| الأداة | الإصدار |
| --- | --- |
| .NET SDK | 10.0.x (مثبّت عبر `global.json`) |
| Docker Desktop | للجولة 2 فقط (PostgreSQL والتشغيل المحلي) |

لا متغيرات بيئة ولا أسرار في هذه الجولة: الدومين نقي بلا قاعدة بيانات ولا شبكة.

## التشغيل
```powershell
dotnet build
```
```powershell
dotnet test
```
مع تقرير التغطية:
```powershell
dotnet test --collect:"XPlat Code Coverage"
```

## البنية
```text
Platform.slnx
├── src/Platform.Domain/          الدومين النقي — لا حزم ولا مراجع مشاريع (يفرضه اختبار معماري)
│   ├── SharedKernel/   Money، CurrencyCode، CurrencyRegistry، المعرّفات القوية، القيم، الأحداث
│   ├── Currency/       ExchangeRateQuote، CurrencyPair، RatePolicy، RateSnapshot، RateResolver
│   ├── Tenancy/        Merchant، MerchantSettings، StatementDisplayMode
│   ├── Parties/        Party، PartyRole، PartyAlias (مع توحيد الأسماء العربية)
│   ├── Ledger/         AccountTransaction، CurrencyConversion، ConversionCalculator، BalanceCalculator، LedgerPostingPolicy، IdempotencyGuard
│   ├── Documents/      Document، DocumentPage، DocumentStateMachine، ProcessingRun
│   ├── Extraction/     ExtractionRecord، ExtractedEntry، ExtractedField، Observation، WrittenBalanceChecker، InvoiceArithmeticValidator
│   └── Statements/     GeneratedStatement، StatementSnapshot، العرض الموحّد
├── tests/Platform.Domain.Tests/  اختبار INV_<id>_ لكل ثابت + خدمات الدومين + اختبارات معمارية
├── db/migrations/0001_initial.sql  مخطط PostgreSQL مع القيود والمشغّلات المقابلة للثوابت
└── docs/                          الخطة، البيانات، المعمارية (ADR)، تصميم النظام، خطة الاختبار، الدين التقني، قائمة الإصدار
```

اتجاه الاعتمادية بين الوحدات (مفروض باختبار `Modules_depend_only_on_allowed_modules`):

```mermaid
flowchart LR
    SK[SharedKernel]
    CUR[Currency] --> SK
    TEN[Tenancy] --> CUR
    PAR[Parties] --> TEN
    LED[Ledger] --> PAR
    DOC[Documents] --> SK
    EXT[Extraction] --> DOC
    EXT --> LED
    STM[Statements] --> LED
```

## مفاهيم أساسية
- **الرصيد يُحسب ولا يُخزَّن:** مجموع المدين − مجموع الدائن للحركات المرحَّلة، لكل طرف ولكل عملة. الموجب على الطرف، والسالب له.
- **الحركة المرحَّلة لا تُعدَّل:** التصحيح بحركة `Reversal` بسبب إلزامي، تحمل تاريخ اليوم.
- **التحويل بين العملات:** `CurrencyConversion` بساقين ولقطة سعر مجمّدة؛ يُرحَّلان ويُعكسان معاً. التقريب يحدث هنا فقط (`AwayFromZero` على خانات العملة الهدف).
- **الليرة القديمة:** `SYP_OLD` ← `SYP` بنسبة ثابتة 100:1 (`Redenomination`). و`SYP_UNSPECIFIED` لا تُرحَّل أبداً.
- **الاستخراج:** ثلاث قيم لكل حقل (مستخرجة، مصحّحة، معتمدة). الحقول عالية الخطورة تحتاج تأكيد المحاسب مهما كانت الثقة.
- **الأخطاء:** كل مخالفة ترمي `DomainException` برمز ثابت مثل `L03.PostedIsImmutable`، يصلح لاستخدامه مباشرة في `problem+json`.
- **الوقت:** الدومين لا يقرأ الساعة؛ كل دالة تأخذ `now` (UTC) و`today` (تاريخ عمل التاجر) من طبقة Application.

## الوثائق
| الملف | المحتوى |
| --- | --- |
| [docs/00-plan.md](docs/00-plan.md) | الخطة المنقّحة، الفجوات والافتراضات |
| [docs/01-data.md](docs/01-data.md) | الكيانات، دورة حياة المستند، الحجم |
| [docs/02-architecture.md](docs/02-architecture.md) | قرارات المعمارية (ADR) والستاك |
| [docs/03-system-design.md](docs/03-system-design.md) | المكونات، API، قاعدة البيانات، الصلاحيات |
| [docs/04-testing.md](docs/04-testing.md) | خطة الاختبار |
| [docs/05-review.md](docs/05-review.md) | نتائج المراجعة والتصحيحات |
| [docs/06-tech-debt.md](docs/06-tech-debt.md) | الدين التقني والتحسينات اللاحقة |
| [docs/07-release-checklist.md](docs/07-release-checklist.md) | قائمة الإصدار وخطة التراجع |

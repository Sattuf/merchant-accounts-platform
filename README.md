# منصة حسابات التجار

[![CI](https://github.com/Sattuf/merchant-accounts-platform/actions/workflows/ci.yml/badge.svg)](https://github.com/Sattuf/merchant-accounts-platform/actions/workflows/ci.yml)

نظام ذمم (مدينون ودائنون) متعدد العملات ومتعدد التجار. المحاسب المركزي يعتمد كل حركة.
البرنامج كامل: دومين، طبقة تطبيق، قاعدة PostgreSQL، واجهة API، وواجهة ويب عربية (RTL).

## ماذا يفعل
- **الأسعار:** إدخال أسعار الشراء والبيع (USD/TRY، USD/SYP…) مع السجل.
- **التجار والأطراف:** زبائن وموردون بأسماء بديلة («ابو محمد»)، وسياسة سعر لكل تاجر أو طرف.
- **الدفتر:** بيع وشراء آجل، دفعات، مرتجعات، مسودة ثم ترحيل، عكس بسبب إلزامي، رصيد لكل عملة.
- **تحويل العملة:** معاينة ثم تأكيد، بسعر مجمّد، يُعكس كاملاً.
- **المستندات:** رفع صورة أو PDF، **قراءة آلية بـ Claude (وGemini احتياطياً)** تقترح السطور مع نسبة ثقة لكل حقل، أو إدخال يدوي، ثم مراجعة كل حقل واعتماد يرحّل الحركة.
- **كشف الحساب:** لكل عملة أو موحّد، طباعة/PDF من المتصفح، Excel، تسليم، استبدال، تنبيه إن تغيّرت الحركات بعده.
- **التدقيق:** كل عملية تُسجَّل حدثاً لا يُعدَّل.
- **الحساب:** تغيير كلمة المرور وتفعيل TOTP.

## المتطلبات
| الأداة | الإصدار | متى |
| --- | --- | --- |
| .NET SDK | 10.0.x (`global.json`) | دائماً |
| Node.js | 24 | لبناء الواجهة |
| Docker | أي إصدار حديث | للتشغيل مع PostgreSQL فقط |

## التشغيل التجريبي (بلا قاعدة بيانات)
البيانات في الذاكرة وتضيع عند الإيقاف. مناسب للتجربة فقط.
```powershell
cd web; npm ci; npm run build; cd ..
```
```powershell
dotnet run --project src/Platform.Api --launch-profile demo
```
افتح http://localhost:5080 وادخل بالحساب التجريبي: `admin@demo.test` / `demo-password-123` (من `appsettings.Development.json`، للتجربة المحلية فقط).

لتطوير الواجهة مع إعادة التحميل الفوري: شغّل الأمر السابق، ثم `npm run dev` داخل `web` وافتح http://localhost:5173.

## التشغيل الحقيقي (Docker + PostgreSQL 17)
```powershell
Copy-Item .env.example .env
```
عدّل كل القيم في `.env`، ثم:
```powershell
docker compose up -d --build
```
التطبيق على http://127.0.0.1:8080. الهجرات تُطبَّق تلقائياً عند الإقلاع، ويُنشأ حساب المدير من `.env` إن لم يوجد.
ضع أمامه وكيلاً عكسياً بـ HTTPS (Caddy أو nginx): الكوكي `Secure` افتراضياً.

النسخ الاحتياطي والاستعادة (قاعدة + ملفات، مع مجموع SHA-256):
```bash
scripts/backup.sh
scripts/restore.sh backups/<timestamp>
```

## القراءة الآلية بالذكاء الاصطناعي
1. ضع المفتاحين في `.env` على الخادم (`ANTHROPIC_API_KEY` و`GEMINI_API_KEY`)، أو أحدهما فقط. **لا تضعهما في أي ملف يُرفع إلى GitHub.**
2. أعد التشغيل: `docker compose up -d`.
3. ارفع صورة صفحة لتاجر: تبدأ القراءة وحدها، وتظهر السطور مع نسبة الثقة (الأحمر ⚠ أقل من 70%). راجع وأكّد واعتمد كالمعتاد.

Claude يقرأ أولاً، وGemini يُستعمل فقط إن فشل Claude. «سجل المعالجة» في صفحة المستند يبيّن من قرأ وسبب أي فشل.
بلا مفاتيح يبقى الإدخال اليدوي. وفي التشغيل التجريبي المحلي يعمل قارئ تجريبي ثابت لتجربة الواجهة دون كلفة.

## الإعدادات (متغيرات البيئة)
| المتغير | الافتراضي | المعنى |
| --- | --- | --- |
| `Store__Mode` | `InMemory` (و`Postgres` في الصورة) | مكان البيانات |
| `ConnectionStrings__Platform` | — | اتصال PostgreSQL (إلزامي مع `Postgres`) |
| `Storage__Root` | — (`/data/files` في الصورة) | مجلد الملفات الأصلية وملفات Excel |
| `Admin__Email` / `Admin__Password` / `Admin__DisplayName` | فارغ | المدير الأول، يُنشأ مرة واحدة |
| `Auth__CookieSecure` | `Always` | `SameAsRequest` لتجربة HTTP محلية فقط |
| `Auth__LoginPerMinute` | 5 | حد محاولات الدخول لكل عنوان |
| `ANTHROPIC_API_KEY` | فارغ | مفتاح Claude للقراءة الآلية |
| `GEMINI_API_KEY` | فارغ | مفتاح Gemini (احتياطي) |
| `Extraction__Providers` | `claude,gemini` | ترتيب المزوّدين؛ `off` يوقف القراءة الآلية |
| `Extraction__AutoOnUpload` | `true` | القراءة تبدأ وحدها عند الرفع |
| `Anthropic__Model` / `Gemini__Model` | `claude-opus-5-5` / `gemini-3.8-flash` | النموذج المستخدم |

## الاختبارات
```powershell
dotnet test
```
```powershell
cd web; npx tsc -b; npx vitest run
```
| المجموعة | العدد | ماذا تغطي |
| --- | --- | --- |
| Domain | 220 | كل ثابت C/L/X؛ تغطية Platform.Domain ≈ 97% (بوابة ≥ 90%) |
| Application | 57 | كل حالات الاستخدام، في الذاكرة محلياً **وعلى PostgreSQL في CI** |
| API | 16 | الأمان (كوكي، رأس CSRF، حد الدخول)، رحلة HTTP كاملة، رموز الأخطاء |
| Web | 12 | عميل API، التسميات والأرقام، صفحة الدخول |

## التكامل المستمر (GitHub Actions)
| المهمة | ماذا تفعل |
| --- | --- |
| .NET build & tests | بناء بلا تحذيرات، اختبارات Domain (بوابة تغطية) وApplication وAPI |
| PostgreSQL 17 | الهجرتان، اختبارات القيود (SQL)، ثم كل اختبارات Application على PostgreSQL حقيقي عبر `MigrationRunner` و`PostgresStore` |
| Web | `npm ci`، فحص الأنواع، الاختبارات، البناء |
| Docker image | بناء الصورة، تشغيل `docker compose`، فحص الصحة والدخول، ثم `backup.sh` |

## البنية
```text
Platform.slnx
├── src/Platform.Domain/          الدومين النقي (القواعد والثوابت)، بلا حزم
├── src/Platform.Application/     حالات الاستخدام، المنافذ (IPlatformStore، IFileStorage…)، العروض
├── src/Platform.Infrastructure/  مخزن الذاكرة، مخزن PostgreSQL (Npgsql)، مشغّل الهجرات، الملفات، Excel
├── src/Platform.Api/             ASP.NET Core: المصادقة، /api/v1، يقدّم الواجهة من wwwroot
├── web/                          React 19 + TypeScript + Vite (RTL)، يُبنى إلى wwwroot
├── tests/                        Domain، Application، Api
├── db/migrations/                0001 المخطط، 0002 المستخدمون (تُضمَّن في Infrastructure)
├── db/tests/constraints.sql      اختبارات القيود والمشغّلات
├── Dockerfile، docker-compose.yml، scripts/   التشغيل والنسخ الاحتياطي
└── docs/                         الخطة، البيانات، المعمارية، التصميم، الاختبار، المراجعة، الدين التقني، الإصدار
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

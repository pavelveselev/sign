# Invest.Sign.Router

Сервис оркестрации подписания документов. Ведёт документы организации по маршрутам подписания: передаёт файл документа
внешнему ПО подписания, дожидается результата и переводит документ на следующий этап.

Сам сервис ничего не подписывает. Подписывает стороннее ПО: оно забирает файл из каталога на подписание и кладёт
подписанный файл и подпись в каталог подписанных.

## Как это работает

> **Текущая схема (подписание через каталоги).** Состояние процесса подписания хранится в **Postgres**
> (проект `Invest.Sign.Router.PosDb`, EF Core code first). Oracle — источник новых документов
> (вьюхи входящих документов) и получатель результата (процедуры записи). Каждую вьюху описывает небольшой класс ленты
> (`IIncomingDocFeed`, для Oracle — наследник `OracleIncomingDocFeed`): он читает вьюху и вызывает её процедуру
> простановки статуса. Маршрут (тип документа) указывает свою ленту типом — `SigningRoute<TDocFeed>`; одну вьюху могут
> читать несколько маршрутов. Путь документа:
>
> 1. Сервис опрашивает вьюхи; для новой строки берёт имя файла из колонки `file_name` (полный путь, например `\\share\path\doc.pdf`, — файл берётся по нему; только имя — файл ищется в `FileSigning:SourceDirectory`).
> 2. Этап `send-to-signing`: перемещает файл из `FileSigning:SourceDirectory` в `FileSigning:SigningDirectory` (каталог для ПО подписания).
> 3. Этап `wait-signed`: ждёт, пока файл и подпись `<имя>.sig` появятся в `FileSigning:SignedDirectory`.
> 4. Он же перемещает оба в `FileSigning:FinalDirectory` и сохраняет подпись в `sign_signature`.
> 5. Этап `write-back`: вызывает процедуру вьюхи в Oracle, которая ставит документу статус `SIGNED` и записывает подпись.
>
> Статус каждого документа — строка `sign_document`, каждое изменение статуса — строка `sign_document_status_history`.
> История по типу и идентификатору документа: `GET /api/documents/{docType}/{docId}/status-history` (или
> `DocumentStatusService.GetStatusHistoryAsync(docType, docId)` в коде), см. [HTTP API](#http-api).

```
 Oracle: вьюхи входящих     ──опрос──────► ┌────────────────┐      ┌─────────────────────┐
                                             │ Invest.Sign.   ├─────►│ Postgres: состояние,│
 каталоги: source → signing → signed → final │ Router         │      │ история, подписи    │
           ◄──────── перемещение файлов ─────┴────────────────┘      └─────────────────────┘
```

- **Только опрос.** Callback'ов и брокера сообщений нет; сервис — инициатор всех взаимодействий. Входящий HTTP —
  только чтение статусов ([HTTP API](#http-api)), на процесс подписания он не влияет.
- **Oracle — вьюхи и процедуры.** Сервис читает вьюхи входящих документов и передаёт результат процедурами записи,
  по одной на вьюху (описаны в [db/contract](db/contract/README.md)); своих таблиц в Oracle у сервиса нет.
- **Несколько реплик.** Документы захватываются арендой (`locked_by`, `locked_until`) оптимистичным `UPDATE`;
  если реплика упала, аренда истекает сама. Время берётся из БД (`clock_timestamp()`), а не из часов реплики.
- **Один шаг — одна транзакция.** Захват аренды, ровно один переход и освобождение аренды выполняются в одной транзакции.
- **Подпись хранится в базе** (`sign_signature`). Каталоги — транспорт, а не хранилище.

### Такт движка

Каждый такт `SigningEngine`:

1. Забирает новые документы из вьюх маршрутов (всего до `DiscoveryBatchSize`, вьюхи делят лимит по кругу) и создаёт
   для них экземпляры маршрутов. Из вьюхи читаются только типы, чьи маршруты на неё ссылаются; маршрут выбирается
   по `doc_type`. Сбой одной вьюхи не мешает читать остальные.
2. По очереди обрабатывает готовые экземпляры (до `BatchSize`): вход в этап, выполнение этапа обработчиком
   (для этапа ожидания — опрос), сохранение подписи, переход к следующему этапу или завершение маршрута.

Бизнес-исходы (отказ, истечение срока, бизнес-ошибка обработчика, несовпадение файла, ошибка условия) — обычные переходы.
Любое другое исключение считается технической ошибкой: шаг повторяется с экспоненциальной задержкой
(`RetryBaseDelay` … `RetryMaxDelay`), после `MaxAttempts` ошибок подряд маршрут завершается с `ATTEMPTS_EXHAUSTED`.

### Статусы

Статус документа — комбинация трёх столбцов:

- `status` — итог по документу, закрытый enum;
- `stage_key` — какой этап выполняется или был последним, **текст** из определения маршрута. Новый этап не требует
  ни изменения enum, ни миграции;
- `stage_state` — фаза этого этапа, закрытый enum, одинаковый для всех этапов.

| Маршрут (`sign_document.status`) | Этап (`sign_document.stage_state`) |
|---|---|
| `ACTIVE` — в работе | `PENDING` — вход в этап выполнен, действие ещё не выполнено |
| `COMPLETED` — все этапы выполнены | `WAITING` — этап ожидания: событие ещё не наступило |
| `REJECTED` — отказ на этапе | `DONE` — выполнен |
| `EXPIRED` — истёк срок этапа | `REJECTED` — отказ |
| `CANCELLED` — отменён | `EXPIRED` — истёк срок; обработчик получил `CancelAsync` |
| `FAILED` — ошибка, повтор невозможен | `FAILED` — ошибка |

## Маршруты

Маршрут описывается классом: **один класс на тип документа** (наследник `SigningRoute<TDocFeed>`, где `TDocFeed` —
лента вьюхи, откуда берутся документы этого типа), все версии маршрута — в нём, каждый этап — класс-наследник
`RouteStage<THandler>` или готовой базы.
Этапы только последовательные; у этапа может быть условие входа по атрибутам документа. Атрибуты — JSON-объект из
дополнительных колонок вьюхи, объявленных в классе ленты (ключ — имя колонки в нижнем регистре), базовые колонки
(`doc_id`, `doc_type`, `file_name`, `content_hash`, `created_at`) — поля `DocumentContext`. Документ определяется парой
`(doc_type, doc_id)`.

### Ленты вьюх

Лента — небольшой класс на вьюху. Он знает имя вьюхи, её процедуру простановки статуса и дополнительные колонки;
колонки, которых нет в списке, не читаются. Лента только начитывает первые строки вьюхи (`ReadAsync(limit)`); сервис
сверяет прочитанное с водяным знаком вьюхи, типами её маршрутов и известными документами, а в конце маршрута этап
`WriteBackStage` вызывает процедуру простановки статуса через ту же ленту.

```csharp
public sealed class ContractFeed(OracleOptions options, IStoredSignatures signatures)
    : OracleIncomingDocFeed(options, signatures)
{
    protected override string View => "sign_contract_v";
    protected override string Procedure => "sign_contract_set_signed";

    protected override IReadOnlyList<FeedAttribute> Attributes { get; } =
    [
        FeedAttribute.Number("amount"),
        FeedAttribute.String("counterparty"),
        FeedAttribute.TimestampWithTimeZone("approved_at"),
    ];
}
```

Ленты маршрутов регистрируются в DI автоматически (`AddSigningRouter`) под своим типом. При старте движок проверяет, что
у каждого маршрута лента есть, имена вьюхи, процедуры и колонок корректны и что две ленты не читают одну вьюху.
Лента не обязана быть Oracle: достаточно реализовать `IIncomingDocFeed` (`ReadAsync` + `ExecuteAsync`) и
зарегистрировать класс до вызова `AddSigningRouter`.

### Классы маршрутов

```csharp
public sealed class DocumentRoute : SigningRoute<IncomingDocumentFeed>   // откуда брать документы этого типа
{
    public override string Code => "document";   // = doc_type

    public override IReadOnlyList<RouteVersion> Versions { get; } =
    [
        new(1, new SendStage(), new WaitStage()),
        new(2, new SendStage(), new WaitStage(), new NotifyStage(), new WriteBack()),
    ];

    // Действие: завершается сразу, срок не нужен.
    private sealed class SendStage : SendToSigningStage
    {
        public override string Key => "send-to-signing";
    }

    // Ожидание: срок обязателен.
    private sealed class WaitStage : WaitSignedStage
    {
        public override string Key => "wait-signed";
        public override TimeSpan? Timeout => TimeSpan.FromDays(7);
    }

    // Условие входа: этап выполняется, только если оно истинно.
    private sealed class NotifyStage : CopyFileStage
    {
        public override string Key => "notify";
        protected override string TargetFolder => "large";
        public override Func<DocumentContext, bool>? Condition => doc => doc.GetDecimal("amount") > 10_000;
    }

    // Результат — в Oracle процедурой вьюхи: выполняет лента маршрута (IncomingDocumentFeed).
    private sealed class WriteBack : WriteBackStage
    {
        public override string Key => "write-back";
        protected override string SignatureStage => "wait-signed";
    }
}
```

- `Timeout` — сколько этап ожидания может находиться в `WAITING`, отсчитывается с первого опроса. `null` (по умолчанию) —
  этап-действие: если его обработчик вернёт `Waiting`, это техническая ошибка.
- `Inputs` — ключи более ранних этапов, чьи результаты нужны этому этапу.
- Экземпляр маршрута запоминает код и версию; новые документы получают наибольшую версию. **Не редактируйте версию,
  по которой могли быть запущены документы** — добавьте новую в `Versions` рядом со старой.
- Маршрут проверяется при старте: уникальные версии и ключи этапов, хотя бы один этап, положительный срок, `Inputs` — только более ранние этапы, не больше
  одного класса на тип документа. Ошибка останавливает запуск.

Пока реальные типы документов неизвестны, по умолчанию регистрируется
[`DocumentRoute`](Invest.Sign.Router/Routes/DocumentRoute.cs) (список — [`DefaultRoutes.All`](Invest.Sign.Router/DefaultRoutes.cs)).
Свои маршруты передаются в `services.AddSigningRouter([new ContractRoute(), ...])`.

### Действия этапов

Что делает этап, решает его обработчик ([`IStageHandler`](Invest.Sign.Router.Core/Abstractions/IStageHandler.cs)).
Один этап делает одно: либо действие, либо ожидание. Готовые этапы из `Infrastructure`:

| Этап | Вид | Что делает |
|---|---|---|
| `SendToSigningStage` | действие | Перемещает файл в каталог на подписание (подключён по умолчанию) |
| `WaitSignedStage` | ожидание | Ждёт файл и подпись, переносит в финальный каталог, сохраняет подпись (подключён по умолчанию) |
| `SmbSendToSigningStage` | действие | То же, что `SendToSigningStage`, но на общем ресурсе SMB |
| `SmbWaitSignedStage` | ожидание | То же, что `WaitSignedStage`, но на общем ресурсе SMB |
| `CopyFileStage` | действие | Копирует файл в каталог |
| `HttpSubmitStage` | действие | Отправляет запрос HTTP-сервису |
| `HttpWaitStage` | ожидание | Опрашивает запрос, созданный `HttpSubmitStage`; по истечении срока отменяет |

```csharp
sealed class ManualStage : CopyFileStage
{
    public override string Key => "manual";
    protected override string TargetFolder => "manual";
}

sealed class SubmitStage : HttpSubmitStage
{
    public override string Key => "auto-submit";
    protected override string Path => "subscriptions";
}

sealed class WaitStage : HttpWaitStage
{
    public override string Key => "auto-wait";
    public override TimeSpan? Timeout => TimeSpan.FromMinutes(10);
    protected override string Path => "subscriptions";
    protected override string SubmitStageKey => "auto-submit";
}

services.AddSigningRouter([new SubscriptionRoute()])
    .AddCopyFileStage()   // секция CopyFile
    .AddHttpStages()      // секция HttpStage
    .AddSmbSigningStages(); // секция SmbSigning
```

- **`CopyFileStage`** копирует файл документа (путь — в атрибуте `file_ref` относительно `CopyFile:SourceRoot`) в каталог
  `CopyFile:TargetRoot/<TargetFolder>` под именем `{docId}_{fileName}` и сразу завершает этап. Запись идёт через временный
  файл с атомарным переименованием, поэтому повтор безопасен.
- **`SmbSendToSigningStage`** / **`SmbWaitSignedStage`** работают как `SendToSigningStage` / `WaitSignedStage`, но
  с каталогами на общем ресурсе SMB (SMBLibrary, SMB2/3, порт 445) без монтирования. Каталоги задаются путями внутри
  ресурса `SmbSigning:Share`; перемещение — переименование на сервере. Каждый шаг открывает своё подключение. Имя файла —
  только имя или UNC-путь на том же сервере и ресурсе (`\\files.local\docs\in\doc.pdf`), иначе маршрут завершается с
  `FAILED`. Вся работа с протоколом — в `SmbClient`.
- **`HttpSubmitStage`** отправляет `POST <Path>` с заголовком `Idempotency-Key: <request_id>` и телом
  `{ requestId, docId, docType, stageKey, attributes }`; ответы `PENDING` и `DONE` завершают этап. **`HttpWaitStage`** опрашивает
  `GET <Path>/<id>` (ресурс должен быть доступен и после завершения запроса) и по истечении срока вызывает
  `DELETE <Path>/<id>`. Ответ: `{ "status": "DONE" | "PENDING" | "REJECTED" | "FAILED", "id", "reason" }`.
  408, 429 и 5xx повторяются, остальные 4xx завершают маршрут с `FAILED` / `STAGE_ERROR`.
- **`WriteBackStage`** (вложенный класс `SigningRoute<TDocFeed>`, выполняет лента маршрута) — обычно последний этап:
  берёт подпись, сохранённую этапом `SignatureStage`; `OracleIncomingDocFeed` вызывает процедуру `Procedure` своей
  вьюхи в отдельной транзакции Oracle
  (`p_doc_id`, `p_doc_type`, `p_status` = `SIGNED`, `p_signature`, `p_signature_name`, `p_signature_sha256`,
  `p_request_id`). Процедура должна быть идемпотентной: после сбоя шаг повторяется с теми же аргументами. Ошибка
  Oracle — техническая ошибка с повтором; если подписи нет, маршрут завершается с `FAILED`.

Свой обработчик подключается этапом `class MyStage : RouteStage<MyHandler>` (настройки — `Settings`) и регистрируется в DI под своим типом
(`services.AddSingleton<MyHandler>()`). Как он устроен:

1. `ExecuteAsync` / `CancelAsync` выполняются **вне** транзакции: в них копируют файлы и вызывают HTTP.
   Они обязаны быть идемпотентны по `RequestId`, потому что после сбоя шаг повторяется.
2. `OnTransitionAsync` выполняется **внутри** транзакции шага, после проверки аренды. В нём пишут свои данные в БД,
   и они фиксируются вместе с переходом этапа.
3. `ExecuteAsync` возвращает исход: `Done`, `Rejected`, `Failed` или — только у этапа ожидания — `Waiting` (этап
   в `WAITING`, вызов повторится через `Engine:PollInterval`). Исключение считается технической ошибкой и повторяется.
4. `Data` из исхода сохраняется в `sign_document.stage_data`, и обработчик получает её при следующих вызовах того же этапа.
   После `Done` она остаётся в `sign_document.stage_results` под ключом этапа, и следующие этапы читают её через
   `StageContext.FindResult(stageKey)`. У каждого этапа свой `RequestId`, поэтому идентификатор во внешней системе
   передаётся этапу ожидания именно так.

Если маршрут ссылается на незарегистрированный обработчик или обработчик отклонил настройки этапа (`ValidateSettings`),
хост не запустится. Любой вызов обработчика должен укладываться в `Engine:LeaseDuration`.

## Структура решения

| Проект | Назначение |
|---|---|
| `Invest.Sign.Router.Core` | Движок, модель, классы маршрутов, абстракции. Не зависит от Oracle и файловой системы |
| `Invest.Sign.Router.PosDb` | База состояния на Postgres (EF Core code first): документы, история статусов, подписи; unit of work, водяной знак обнаружения, чтение истории |
| `Invest.Sign.Router.OracleDb` | База лент вьюх входящих документов (`OracleIncomingDocFeed`): чтение вьюхи и вызов её процедуры статуса |
| `Invest.Sign.Router.Infrastructure` | Обработчики этапов (подписание через каталоги, копирование файла, HTTP), чтение файлов с общего ресурса |
| `Invest.Sign.Router` | Хост (ASP.NET Core): DI, конфигурация, цикл тактов, HTTP API статусов; ленты вьюх (`Feeds/`) и маршруты (`Routes/`) |
| `Invest.Sign.Router.Tests` | Модульные тесты `Core` на фейках |
| `Invest.Sign.Router.IntegrationTests` | Тесты на реальных Oracle и Postgres в контейнерах (Testcontainers) |
| `db/` | SQL-скрипты: схема сервиса, спецификация внешнего контракта, заглушка внешней стороны — см. [db/README.md](db/README.md) |

Вся логика переходов живёт в `Core` и тестируется без БД.

## Требования

- .NET SDK 10
- Oracle 19c или новее
- Docker — только для интеграционных тестов

## База данных

### Postgres (состояние)

| Таблица | Содержимое |
|---|---|
| `sign_document` | Текущий статус документа: одна строка на документ — маршрут, аренда, текущий этап |
| `sign_document_status_history` | История изменения статусов, только вставка: событие + снимок статусов документа и этапа |
| `sign_signature` | Подписи (`bytea`, SHA-256, размер), одна на этап, только вставка |

Подписи — в отдельной таблице, а не в `sign_document`: у документа может быть несколько подписей (по одной на этап),
а двоичное содержимое не должно утяжелять строку, которую движок опрашивает и обновляет на каждом шаге.

Схема меняется только миграциями EF (`Invest.Sign.Router.PosDb/Migrations`); сервис при старте её не меняет.

```powershell
# новая миграция после изменения модели
dotnet ef migrations add <Name> --project Invest.Sign.Router.PosDb
# идемпотентный SQL-скрипт для DBA
dotnet ef migrations script --idempotent --project Invest.Sign.Router.PosDb -o db/postgres/schema.sql
# или применить напрямую
$env:SIGN_POSTGRES = "Host=...;Database=...;Username=...;Password=..."; dotnet ef database update --project Invest.Sign.Router.PosDb
```

Новые документы обнаруживаются по водяному знаку, своему у каждой вьюхи: вьюха Oracle читается начиная с самого
позднего `created_at` известного документа **из этой вьюхи** (`sign_document.source_view`) минус
`Router:DiscoveryLookback`, уже известные документы отфильтровываются. Вьюха, из которой ещё не было документов,
читается с начала.

### Oracle

Сервис не меняет схему при старте: скрипты из `db/` накатывает Oracle-разработчик.

| Папка | Содержимое | От чьего имени |
|---|---|---|
| `db/contract/` | Спецификация внешних вьюх и процедур (документ) | — |
| `db/stub/` | Заглушка внешней стороны для разработки и тестов | владелец внешней схемы |

Порядок настройки базы для разработки описан в [db/README.md](db/README.md).

## Конфигурация

Настройки читаются из `appsettings.json`, переменных окружения (`Oracle__ConnectionString` и т. п.) и user secrets.
Все секции проверяются при запуске: ошибка конфигурации останавливает хост.

| Ключ | По умолчанию | Описание |
|---|---|---|
| `Oracle:ConnectionString` | — | Строка подключения ODP.NET; нужны `SELECT` на вьюхи входящих документов и `EXECUTE` на процедуры записи. **Не храните в репозитории** |
| `Oracle:ExternalSchema` | — | Схема объектов внешнего контракта |
| `Oracle:CommandTimeoutSeconds` | `30` | Тайм-аут одной SQL-команды |
| `Postgres:ConnectionString` | — | Строка подключения Npgsql к базе состояния. **Не храните в репозитории** |
| `Postgres:CommandTimeoutSeconds` | `30` | Тайм-аут одной SQL-команды |
| `FileSigning:SourceDirectory` | — | Абсолютный путь: откуда берётся файл документа |
| `FileSigning:SigningDirectory` | — | Куда файл перемещается на подписание |
| `FileSigning:SignedDirectory` | — | Куда ПО подписания кладёт подписанный файл и подпись |
| `FileSigning:FinalDirectory` | — | Куда сервис перемещает подписанный файл и подпись |
| `FileSigning:SignatureSuffix` | `.sig` | Суффикс файла подписи: `doc.pdf` → `doc.pdf.sig` |
| `FileSigning:IoTimeout` | `00:01:00` | Максимальное время файловых операций одного шага |
| `Router:DiscoveryLookback` | `1.00:00:00` | Окно перечитывания вьюхи входящих до водяного знака |
| `SignedFiles:Root`, `SignedFiles:ReadTimeout` | — | Только с `AddSignedFiles()`: корень общего ресурса для обработчиков, возвращающих ссылку на файл |
| `CopyFile:SourceRoot`, `CopyFile:TargetRoot` | — | Только с `AddCopyFileStage()`: абсолютные корни исходных и целевых файлов |
| `CopyFile:CopyTimeout` | `00:01:00` | Максимальное время копирования одного файла |
| `SmbSigning:Server`, `SmbSigning:Share` | — | Только с `AddSmbSigningStages()`: сервер SMB и имя ресурса |
| `SmbSigning:Domain`, `SmbSigning:UserName`, `SmbSigning:Password` | — | Учётная запись SMB; пустое имя — анонимный вход. **Пароль не храните в репозитории** |
| `SmbSigning:SourceDirectory`, `SigningDirectory`, `SignedDirectory`, `FinalDirectory` | — | Каталоги — пути внутри ресурса (`in\signing`), как у `FileSigning` |
| `SmbSigning:SignatureSuffix` | `.sig` | Суффикс файла подписи |
| `SmbSigning:ResponseTimeout` | `00:00:10` | Сколько ждать ответа сервера на один запрос SMB |
| `SmbSigning:IoTimeout` | `00:01:00` | Максимальное время операций одного шага, включая подключение |
| `HttpStage:BaseAddress` | — | Только с `AddHttpStages()`: адрес HTTP-сервиса этапов |
| `HttpStage:Timeout` | `00:00:30` | Тайм-аут одного HTTP-запроса |
| `Router:TickInterval` | `00:00:05` | Пауза между тактами, если такт не выбрал пачку целиком |
| `Router:ShutdownTimeout` | `00:01:00` | Сколько ждать завершения текущего шага при остановке |
| `Router:ReplicaName` | `POD_NAME` или имя машины | Основа идентификатора реплики; к ней добавляется случайный суффикс |
| `Engine:LeaseDuration` | `00:05:00` | Длительность аренды; должна превышать самый долгий шаг |
| `Engine:PollInterval` | `00:01:00` | Как часто опрашивается результат этапа в `WAITING` |
| `Engine:BatchSize` | `20` | Максимум экземпляров маршрутов за такт |
| `Engine:DiscoveryBatchSize` | `100` | Максимум новых документов за такт |
| `Engine:MaxAttempts` | `10` | Технических ошибок подряд до завершения маршрута |
| `Engine:RetryBaseDelay` | `00:00:30` | Задержка после первой технической ошибки, дальше удваивается |
| `Engine:RetryMaxDelay` | `00:30:00` | Верхняя граница задержки повтора |

Пример для локальной разработки:

```powershell
cd Invest.Sign.Router
dotnet user-secrets set "Oracle:ConnectionString" "User Id=sgn_service;Password=...;Data Source=localhost:1521/XEPDB1"
dotnet user-secrets set "Oracle:ExternalSchema" "SGN_EXT"
dotnet user-secrets set "Postgres:ConnectionString" "Host=localhost;Database=sign;Username=sign;Password=..."
```

В Kubernetes `terminationGracePeriodSeconds` должен быть больше `Router:ShutdownTimeout`.

## HTTP API

Адрес задаётся стандартно для ASP.NET Core: `ASPNETCORE_HTTP_PORTS`, `ASPNETCORE_URLS` или ключ `Urls`
(локально — `http://localhost:5080` из `launchSettings.json`). **Аутентификации нет**: эндпоинт отдаёт статусы и
историю любого документа, закрывайте его сетью или шлюзом.

`GET /api/documents/{docType}/{docId}/status-history` — текущий статус документа и история его изменений.
Идентификатор уникален только в пределах типа, поэтому в адресе оба.

- `200` — документ найден; `404` — сервис ещё не обнаружил документ с таким `doc_type` и `doc_id`.
- `history` упорядочена по времени; `payload` — подробности события (JSON-объект).

```json
{
  "docId": "doc-1",
  "docType": "document",
  "status": "COMPLETED",
  "statusReason": null,
  "stageKey": "wait-signed",
  "stageState": "DONE",
  "createdAt": "2026-11-26T10:00:00.12+00:00",
  "updatedAt": "2026-11-26T10:05:12.34+00:00",
  "history": [
    { "at": "2026-11-26T10:00:00.12+00:00", "eventType": "ROUTE_CREATED", "status": "ACTIVE",
      "statusReason": null, "stageKey": null, "stageState": null,
      "payload": { "docId": "doc-1", "docType": "document", "sourceView": "sign_incoming_document_v", "routeCode": "document", "routeVersion": 1 },
      "actor": "router-0-1a2b3c4d" },
    { "at": "2026-11-26T10:05:12.34+00:00", "eventType": "ROUTE_FINISHED", "status": "COMPLETED",
      "statusReason": null, "stageKey": "wait-signed", "stageState": "DONE",
      "payload": { "status": "COMPLETED", "reason": null, "details": null },
      "actor": "router-0-1a2b3c4d" }
  ]
}
```

## Сборка и запуск

```powershell
dotnet build Invest.Sign.Router.slnx
dotnet run --project Invest.Sign.Router
```

Предупреждения компилятора и NuGet считаются ошибками (`Directory.Build.props`).

## Тесты

```powershell
dotnet test Invest.Sign.Router.slnx
```

- `Invest.Sign.Router.Tests` — модульные тесты движка и маршрутов, внешних зависимостей не требуют.
- `Invest.Sign.Router.IntegrationTests` — поднимают Oracle XE (`gvenzl/oracle-xe`) и Postgres в Docker; в Oracle создаются схема
  заглушки `SGN_EXT` (скрипты `db/stub`) и читающая учётная запись `SGN_SERVICE`. Прогоняются чтение вьюхи, хранилище
  Postgres, сценарии подписания через каталоги и хост целиком.
  Если Docker недоступен, тесты с контейнерами пропускаются с указанием причины. Первый запуск дольше из-за загрузки образа.

# ClubShell Central Server — дизайн реализации (v1)

Статус: утверждённый план для реализации срезами S0–S6. Источник истины для провода — `deepunites/club-contracts`
ветки `shell-changes-p0-p1` (коммит `52a895a`): `openapi/openapi.yaml` (бандл), `openapi/fragments/*`,
`asyncapi/asyncapi.yaml`. Если этот документ расходится с контрактом, прав контракт, а документ нужно поправить.
Ссылки: `cs/` = этот репозиторий (club-shell `main` af4eb43), `cc/` = club-contracts, `srv@1c68cc8:` = файл в
истории `deepunites/club-server` (`git show 1c68cc8:<path>`), `mock/` = `cs/tools/MockServer/src`,
`frag/` = `cc/openapi/fragments`.

---

## 1. Цель, границы, что v1 НЕ делает

**Цель.** Сервер для одного клуба (архитектура допускает сеть клубов), который заменяет `tools/MockServer` в
продакшене и проходит те же проверки:

- реализует все 75 операций с `x-server-status: required`: admin 44, agents 8, sessions 7, auth 5, users 5, games 3,
  pcs 1, updates 1, wallet 1;
- реализует канал `/ws/agent` из AsyncAPI: все операции с `x-server-status: required` (§6);
- на остальные 27 операций контракта отвечает `501`, кроме `getBalance`, `reportAntiCheat`, `getTransactions` и
  `callAdmin` (касса, часть 3), которые реализуются сверх контракта (список ниже) — итого 23 × 501;
- является единственным авторитетом по деньгам, времени сеансов и статусу ПК.

**Границы.**

| В v1 | Не в v1 |
|---|---|
| REST `/api/v1/*` для агента, игрока (через агента) и кассы | Магазин/заказы, чат, бронирование, турниры, topup-intent, apps, пул аккаунтов, облачные сохранения |
| `/ws/agent` (команды, ack, пуши, keepalive) | WS для кассы (касса опрашивает, `frag/paths-admin.yaml:500-501`) |
| PostgreSQL 18, один инстанс сервера | Горизонтальное масштабирование (§6.8) |
| Биллинг сеансов, кошелёк, смены X/Z, контроль кассира, здоровье ПК, автоматизация, вебхуки | Удалённый рабочий стол, скриншоты, команда `update`, публикация обновлений |
| Команды кассы `message`/`lock`/`unlock`/`reboot`/`shutdown` | `screenshot`, `remoteControl*`, `update`, `setPolicy` из кассы |
| Каталог игр и товаров из seed-файлов (§12 D-14); товары кассы (владелец заводит и убирает в архив, D-58), бар на кассе (D-52) | CRUD игр (в контракте его нет), заказы из киоска |

**notImplemented → 501.** Каждая операция контракта с `x-server-status: notImplemented` (плюс
`POST /admin/notifications/test`) замаплена и отвечает так:

```
HTTP/1.1 501 Not Implemented
X-Trace-Id: <эхо или новый>
X-Server-Time: 2026-09-28T10:00:00.000Z
Content-Type: application/json

{"error":{"code":"notImplemented","message":"Operation <operationId> is not implemented by this server","details":{"reason":"notImplemented"},"traceId":"<id>"}}
```

- `Retry-After` не отправляется. Маршрут существует, поэтому `404` здесь не бывает никогда.
- Сначала проверяется аутентификация в режиме операции (agent/user/staff), затем сразу отдаётся 501. Тело не
  валидируется.
- Таблица 501 строится при старте из `server/contracts/openapi.yaml` (порт `srv@1c68cc8:src/Club.Server/Api/ContractStatus.cs`).
  Реализованные операции исключаются по их `operationId`; `getBalance`, `reportAntiCheat`, `getTransactions` и
  `callAdmin` стоят в этом списке явно,
  хотя в контракте они notImplemented. Тест «каждая notImplemented-операция отвечает 501, никогда 404» переносится
  из `srv@1c68cc8:tests/Club.Server.Tests/AgentApiTests.cs:209-234` и пропускает этот явный список.
- Код ошибки — `notImplemented`, **не** `serverUnavailable`, как было в `srv@1c68cc8` (`ContractStatus.cs:54`), см.
  `cc/openapi/base.yaml:993-1003`.
- Флаги в конфиге агента явно выключают фичи, которые упираются в 501 (§5.9). Поэтому текущие агенты такие
  операции не вызывают, а старые агенты не разгоняют circuit breaker (`cc/openapi/base.yaml` §8).

Отступления от «ровно 75» оформляются PR в club-contracts; до его слияния сервер реализует их как дополнительные
(§12, «Изменения контракта»):

- `GET /wallet/{userId}/balance` (`getBalance`) — делаем required (агент на 501 даёт жёсткую ошибку,
  `SessionHandlers.cs:651-672`);
- `GET /wallet/{userId}/transactions` (`getTransactions`) — история кошелька в киоске (агент отдаёт 501 шеллу как
  ошибку, страница «Кошелёк» показывала «функция недоступна»): новые первыми, `Paging` (50, максимум 200), `type` —
  `400 enum`, `from`/`to` — `400 format`; `topup-intent` остаются 501 — провайдера оплаты нет, пополнение на кассе;
- `POST /anticheat/report` (`reportAntiCheat`) — 204 и запись в `anticheat_reports`: WS-событие теряется, пока ПК
  офлайн, а REST-путь агент ставит в очередь; поэтому `config.anticheat.reportViolations=true` (§5.9);
- `/users/{userId}/game-settings*`: с 1.0.33 хранятся на сервере (D-114, `Users/PlayerSettingsEndpoints.cs`);
- `PATCH /admin/games/{id}` и поле `AdminGame.settingsPaths` — без них падает `CatalogPage.tsx:200-202`;
- `GET /admin/network`, `POST /admin/network/clubs` → 501.

---

## 2. Структура решения

### 2.1 Проекты и размещение

```
server/
  Directory.Build.props          импортирует ../Directory.Build.props; net10.0, LangVersion 14, IsTestProject для tests/
  ClubShell.Server.sln           Server + Server.Tests + (ссылки) src/ClubShell.Contracts, src/ClubShell.Core
  README.md                      запуск, конфиг, деплой, ротация ключей
  contracts/
    openapi.yaml, asyncapi.yaml  вендорная копия бандла club-contracts
    openapi.json, asyncapi.json  генерируются из yaml (для JsonSchema.Net в тестах: ответы REST и кадры WS)
    REF                          sha коммита club-contracts (сейчас 52a895a)
  scripts/sync-contracts.ps1     копирует из ../club-contracts, пишет REF, конвертирует в json (python yaml, как srv@1c68cc8:scripts/sync-contracts.sh)
  src/ClubShell.Server/          ASP.NET Core minimal API, net10.0
  tests/ClubShell.Server.Tests/  xunit + WebApplicationFactory + временная PostgreSQL
  Dockerfile, compose.yaml       (S6; контекст сборки — корень репо: нужны src/ClubShell.Contracts и корневые props)
  railway.toml                   (S6) конфиг Railway (§S6)
```

Решения, которые учитывают уже существующий репозиторий:

- **global.json.** На main `8.0.400`; ветка поднимает до `10.0.100` / `latestFeature`, а `latestFeature` не
  переходит мажорную версию. Поэтому весь репозиторий (и агент) собирается SDK 10: `setup-dev-vm.ps1` ставит SDK 10
  и SDK 8 (рантайм 8.0 для тестов агента), `dev.ps1` проверяет SDK 10. Агентские проекты остаются `net8.0`
  (`cs/src/*/*.csproj`). С SHELL_CHANGES 38 (2026-10-25) агент, его библиотеки, тесты и ContractsGen — `net10.0`, агент
  публикуется self-contained; рантайм 8.0 в CI больше не ставится.
- **Корневой `Directory.Build.props`.** Фиксирует `LangVersion 12.0` и признаёт тестовыми только проекты под
  `cs/tests/` (`cs/Directory.Build.props:10, 38-41`). Поэтому `server/Directory.Build.props` переопределяет
  `LangVersion` на 14 и сам ставит `IsTestProject=true` для `server/tests/**`.
- **Central Package Management** (`cs/Directory.Packages.props`). Новые версии добавляются туда в группу
  `Server`:

  | Пакет | Версия |
  |---|---|
  | Npgsql | 10.0.3 |
  | Dapper | 2.1.89 |
  | FluentMigrator.Runner.Postgres | 8.0.1 |
  | Microsoft.IdentityModel.JsonWebTokens | 8.23.0 |
  | YamlDotNet | 18.1.0 |
  | Microsoft.AspNetCore.Mvc.Testing | 10.0.12 |
  | JsonSchema.Net | 9.4.0 |

  Версии совпадают с `srv/Club.Server.csproj:7-11` и тестами club-server. Для xunit, Test.Sdk и coverlet берутся уже
  закреплённые в репо версии. Глобальный `Microsoft.CodeAnalysis.NetAnalyzers 8.0.0` распространяется и на сервер.
  SDK 10 предупреждает, что его анализаторы новее пакета. В S0 в корневой `Directory.Build.props` ставится
  `_SkipUpgradeNetAnalyzersNuGetWarning=true`. Так весь репозиторий собирается на SDK 10.0.401 без предупреждений:
  проверено локально, 502/502 теста агента зелёные.
- **Отдельный `server/ClubShell.Server.sln`**, а не `ClubShell.sln`. CI-job `dotnet` работает на `windows-latest`
  без PostgreSQL (`cs/.github/workflows/ci.yml:165-186`). Серверный job — отдельный, ubuntu + `postgres:18` (S6).
- **ClubShell.Contracts** подключается через `ProjectReference` `../../../src/ClubShell.Contracts/ClubShell.Contracts.csproj`:
  net10 ссылается на библиотеку net8.0 без проблем. `ClubShell.Core` нужен **только тестам** — там реальный
  `ServerClient` (§10b).

### 2.2 Папки `server/src/ClubShell.Server`

| Папка | Содержимое (ключевые файлы) | Операции |
|---|---|---|
| `Infrastructure/` | `ApiErrors.cs` (`ApiException`, `ApiErrorMiddleware`: трассировка, X-Server-Time, конверт), `ServerJson.cs` (§2.4), `ContractStatus.cs` (501), `Database.cs` + `DapperSetup.cs` (миграции под advisory lock), `ETag.cs`, `Paging.cs`, `ClubTime.cs` (IANA-зона клуба), `AdvisoryLocks.cs` (ключи), `RateLimits.cs`, `Cors.cs` | — |
| `Db/Migrations/` | `M0001_Core.cs` … (§4) | — |
| `Auth/` | `TokenService.cs` (RS256), `AgentAuthMiddleware.cs` (режимы club/none/agent/user/staff), `RequestSignature.cs`, `ReplayLog.cs`, `UserTokens.cs`, `StaffTokens.cs`, `Passwords.cs` (PBKDF2), `AuthContext.cs`, `PlayerAuthEndpoints.cs` | auth ×5 |
| `Agents/` | `AgentEndpoints.cs`, `PcRepository.cs`, `CommandRepository.cs`, `AgentConfigBuilder.cs`, `TelemetryIngest.cs`, `PcStatus.cs` (выведение статуса) | agents ×8, `getPc` |
| `Realtime/` | `AgentSocketHub.cs` (порт srv@1c68cc8), `CommandDispatcher.cs`, `Pushes.cs` | `/ws/agent` |
| `Sessions/` | `SessionEndpoints.cs`, `SessionRepository.cs`, `SessionService.cs` (create/pause/resume/extend/end — общее для киоска и кассы), `SessionClock.cs`, `SessionEventsApplier.cs`, `SessionTickWorker.cs` | sessions ×7 |
| `Sessions/Billing/` | `Pricing.cs` (quote, §5.1), `PurchaseRules.cs` (§5.2), `Settlement.cs` (возврат и постоплата) | — |
| `Wallet/` | `Ledger.cs` (единственная точка записи денег), `WalletEndpoints.cs` | `getTariffs`, `GET /wallet/{userId}/balance` |
| `Users/` | `UserEndpoints.cs`, `UserRepository.cs`, `PlayerStats.cs`, `Loyalty.cs`, `GameSettingsStubs.cs` | users ×5 |
| `Games/` | `GameEndpoints.cs`, `CatalogRepository.cs`, `CatalogSeed.cs` | games ×3 |
| `Updates/` | `UpdateEndpoints.cs` (всегда 204 после валидации) | `getUpdateManifest` |
| `Admin/` | `AdminJson.cs`, `StaffAuthMiddleware` (в `Auth/`), подпапки ниже | admin ×44 |
| `Admin/Staff/` | login/logout/me, CRUD персонала | 6 |
| `Admin/Counter/` | overview, open/extend/end, topup, pc command | 6 |
| `Admin/Shifts/` | смена, X/Z | 3 |
| `Admin/Clients/` | клиенты, пароль, карта, транзакции, промокод | 7 |
| `Admin/Club/` | настройки, api-key, `ClubSettings.cs` (jsonb + JsonSchema-валидация) | 4 |
| `Admin/Pricing/` | тарифы CRUD, quote | 5 |
| `Admin/Pcs/` | карта зала CRUD | 4 |
| `Admin/Stock/` | товары, приёмка | 3 |
| `Admin/Catalog/` | игры (+ PATCH settingsPaths) | 1 (+1) |
| `Admin/Health/` | здоровье ПК, тикеты, `HealthWorker.cs` | 3 |
| `Admin/Control/` | журнал (`Audit.cs`), флаги, `/admin/control` | 1 |
| `Admin/Reports/` | `/admin/reports` | 1 |
| `Admin/Automation/` | `AutomationHooks.cs` (правила) | — |
| `Admin/Webhooks/` | `WebhookOutbox.cs`, `WebhookWorker.cs` | — |
| `Idempotency/` | `Idempotency.cs` (таблица, выполнение в одной транзакции) | — |
| `Program.cs` | композиция (§2.3) | `/health` |

Каждая область — статический класс `MapXxxEndpoints(this IEndpointRouteBuilder)` с `MapGroup(prefix)`, как в
`srv/Program.cs:71-77`. Интерфейсов с единственной реализацией нет. Репозитории — `sealed` классы над
`NpgsqlDataSource` (стиль `srv/MachineRepository.cs`).

### 2.3 Композиция (`Program.cs`, стиль club-server)

1. Опции связываются вручную: `GetSection("X").Get<XOptions>() ?? new()`, регистрируются как singleton. Время —
   только через `TimeProvider.System` (`srv/Program.cs:15-33`).
2. `NpgsqlDataSource` — singleton. При `Database:MigrateOnStart=true` миграции идут под `pg_advisory_lock('CSMig')`.
3. Порядок middleware:
   1. IP клиента. Если задан `Proxy:ClientIpHeader`, адрес берётся из этого заголовка; для Railway это
      `X-Real-IP`, а список адресов прокси Railway не публикует. Иначе, при заданном `Proxy:Trusted`, работает
      `ForwardedHeaders`. От этого адреса зависят rate limit и аудит (§3.6, §3.7).
   2. `ApiErrorMiddleware` — первым;
   3. `Cors` — только `/api/v1/admin`;
   4. `UseWebSockets`;
   5. `RateLimiter`;
   6. `AgentAuthMiddleware` — `/api/v1/*` кроме `/admin`;
   7. `StaffAuthMiddleware` — `/api/v1/admin/*`.
4. Маршруты: `Map*Endpoints()`, затем `app.Map("/ws/agent", hub.HandleAsync)`, затем
   `MapNotImplemented(ContractStatus, implemented)` и в конце fallback `/api/v1/{**}` → `404 notFound`
   `details.route`.
5. Фоновые воркеры (§8) регистрируются, только если `Workers:Enabled`. Тесты выключают их и вызывают
   `RunOnceAsync` напрямую.
6. В конце — `public partial class Program;`.

### 2.4 JSON: байт-в-байт с агентом

| Поверхность | Опции | Почему |
|---|---|---|
| Агент/игрок (`/api/v1/*` кроме admin), WS | `JsonDefaults.Options` из `cs/src/ClubShell.Contracts/Serialization/JsonDefaults.cs`. Для DTO, которые есть только на сервере: `new JsonSerializerOptions(JsonDefaults.Options) { TypeInfoResolver = JsonTypeInfoResolver.Combine(ContractsJsonContext.Default, ServerJsonContext.Default) }` | Те же camelCase, строковые enum с fallback `Unknown`, `.fffZ`, `WhenWritingNull`. Контракт допускает отсутствие поля вместо null для агента (`cc/openapi/base.yaml:16-18`). `ServerError.Details` уже помечен `JsonIgnore(Never)` (`ErrorCode.cs:184-188`) |
| Касса (`/api/v1/admin/*`) | `AdminJson.Options` = копия с `DefaultIgnoreCondition = Never` | `T\|null` в admin-схемах обязателен и сравнивается через `=== null` (`frag/schemas-admin.yaml:7-22`; `MapPage.tsx:91`) |
| Ввод | `UnmappedMemberHandling.Skip`, `NumberHandling.Strict`. `unknown` в enum → `400 validation reason=enum` | `cc/openapi/base.yaml:201-212` |

- DTO агента и игрока **не дублируются**: `AgentRegisterRequest`, `HeartbeatRequest`, `WsFrame`,
  `ServerCommandEnvelope`, `CommandAck`, `TelemetryBatch` (`Commands/ServerCommand.cs`), `Policy` и
  `AgentServerConfig` (`Pc/PcInfo.cs`), `Session`, `SessionCreateRequest` (`Session/*`), `Balance`, `Tariff`,
  `Transaction` (`Wallet/*`), `ServerError`, `ErrorCode` (`Errors/ErrorCode.cs`, 21 код, включая `NotImplemented`)
  берутся из Contracts.
- Если нужного DTO там нет (ответы `register`/`refresh`, `QrLoginStart`, `UserStats` и т.п.), его добавляют **в
  ClubShell.Contracts**: агент тоже его читает, и CI `contracts-drift` проверит TS/Rust-зеркала.
- Admin-DTO пишутся вручную как records в `Admin/**/Dtos.cs`: их нет в Contracts, TS-источник — `apps/admin/src/api.ts`.
- Форму всех DTO проверяют схемные тесты (§10a).

### 2.5 Конфигурация (`appsettings.json`, значения по умолчанию)

| Секция:ключ | По умолчанию | Назначение |
|---|---|---|
| `ConnectionStrings:Club` | — (обязателен) | Npgsql |
| `Database:MigrateOnStart` | `true` | |
| `Database:LockTimeoutMs` / `StatementTimeoutMs` | `5000` / `25000` | D-121: `lock_timeout` / `statement_timeout` каждого соединения пула (startup `Options`); `SET LOCAL` транзакции важнее; `-1` — не задавать |
| `Database:MigrationLockTimeoutMs` | `15000` | D-121: ожидание блокировки миграцией (без `statement_timeout`), до 5 попыток |
| `Contracts:OpenApiPath` | `contracts/openapi.yaml` (копируется в output) | таблица 501 |
| `Auth:Issuer` / `Auth:Audience` | `clubshell-server` / `club-agent` | JWT агента |
| `Auth:SigningKeyPath` | `data/jwt-signing-key.pem` | RSA-3072, создаётся при первом старте (§3.2) |
| `Auth:PepperPath` | `data/pin-pepper.key` | 32 случайных байта, создаются при первом старте; HMAC для PIN персонала |
| `Auth:OwnerPinPath` | `data/owner-pin.txt` | Сгенерированный PIN первого владельца (0600, D-77). Пусто — файла нет, на первом старте нужен `Club:OwnerPin` |
| `Auth:AgentTokenMinutes` | `60` | |
| `Auth:RefreshTokenDays` | `30` | |
| `Auth:UserTokenHours` | `12` | Предел непрерывного входа игрока (N3) |
| `Auth:StaffTokenSlidingHours` / `StaffTokenAbsoluteDays` | `12` / `7` | |
| `Auth:SignatureWindowSec` | `300` | |
| `Auth:ReplayMode` | `Log` | `Log` \| `Reject` (§3.3) |
| `Club:Name` | `ClubShell` | bootstrap единственного клуба |
| `Club:TimeZone` | `Asia/Tashkent` | |
| `Club:EnrollmentKey` / `Club:PreviousEnrollmentKey` | `""` / `""` | `X-Club-Key` агента. Пустое значение закрывает регистрацию |
| `Club:AutoApprovePcs` | `false` (Development: `true`) | |
| `Club:OwnerPin` | `""` | При пустой таблице `staff`: создать владельца с этим PIN (4–8 цифр, иначе старт падает; значение не печатается). Пусто → случайный 6-значный PIN в `Auth:OwnerPinPath`, в лог — только путь (D-77). Со `staff` не используется: каждый старт напоминает убрать |
| `Club:OfflineLogin` | `true` | Выдавать `offlineHash` |
| `Club:GuestLogin` | `true` | Иначе `403 guestDisabled` |
| `Realtime:PingSec` / `PongTimeoutSec` / `MaxFrameBytes` | `20` / `20` / `1048576` | D-118: pong 10 → 20 с, любой кадр агента после ping — тоже ответ |
| `Realtime:SendTimeoutSec` | `30` | D-140: кадр, не ушедший за это время, — ПК не читает сокет, соединение закрывается |
| `Realtime:HubLockWaitSec` | `90` | D-118: сколько ждать `CSHub`, пока заменяемый экземпляр её держит |
| `Agents:HeartbeatSec` | `30` | |
| `Agents:OfflineAfterSec` | `90` | Нет WS и heartbeat старше этого → `offline` |
| `Agents:CommandTtlMin` | `10` | `expiresAt` для lock/unlock/reboot/shutdown/message |
| `Agents:AckWaitSec` | `30` | Ожидание ack в `adminCommand` |
| `Agents:RegisterProof` | `audit` | `off` \| `audit` \| `enforce`: чем одобренный ПК доказывает перерегистрацию (§3.2, D-78). Агенту не передаётся |
| `Agents:ReenrollWindowMin` | `60` | Сколько минут после `maintenance:true` владельца офлайн-ПК может перерегистрироваться без доказательства (D-78) |
| `Sessions:TickMs` | `1000` | |
| `Sessions:GraceSec` | `60` | → `AgentServerConfig.session.graceSec` |
| `Sessions:MaxOfflineMinutes` | `240` | |
| `Sessions:ResyncSec` | `30` | |
| `Sessions:PostpaidCreditLimit` | `0` | Тиёны; `null` = без лимита (владелец, §12) |
| `RateLimit:AgentPerMinute` / `AgentBurst` | `600` / `100` | |
| `RateLimit:PinAttempts` / `PinWindowSec` | `5` / `900` | Неверные PIN с одного источника в клубе (D-76) |
| `RateLimit:PinClubAttempts` / `PinClubWindowSec` / `PinTrustedAttempts` / `PinDeviceTrustDays` | `30` / `86400` / `30` / `60` | Клубные лимиты неверных PIN для новых и для доверенных браузеров (`0` — выключить), срок доверия браузеру после входа (D-76) |
| `Cors:AllowedOrigins` | `[]` (Development: `http://localhost:1431`, `http://localhost:5174`) | Касса |
| `Idempotency:TtlHours` | `24` | |
| `Telemetry:RetentionDays` | `8` | Здоровью нужна неделя плюс сутки |
| `Webhooks:TimeoutSec` / `Retries` / `AllowPrivateTargets` | `5` / `3` / `false` (Development: `true`) | |
| `Catalog:GamesSeedPath` / `ProductsSeedPath` / `PolicySeedPath` | `data/games.json` / `data/products.json` / `data/policy.json` | §12 D-14 |
| `Workers:Enabled` | `true` | Тесты: `false` |
| `Seed:Dev` | `false` (Development: `true`) | Владелец 0000, кассир 1111, тариф Standard 12 000 сум/ч, группы staff/student — то, что ждёт `console.spec.ts` |
| `Diskless:BaseUrl` | `""` | Фаза 2 (§9) |
| `Proxy:Trusted` | `[]` | CIDR прокси для `ForwardedHeaders` |
| `Proxy:ClientIpHeader` | `""` (Railway: `X-Real-IP`) | Заголовок с IP клиента, заданный прокси. Включать, только если сервер доступен исключительно через этот прокси |
| env `PORT` | — | Если задан, Kestrel слушает `http://0.0.0.0:$PORT` (так Railway передаёт порт). Иначе действует `ASPNETCORE_HTTP_PORTS` образа (8080) |

Секреты не лежат в `appsettings.json`: их задают через переменные окружения `Club__EnrollmentKey` и т.п. или
`appsettings.Production.json` вне репозитория. Пустой секрет закрывает соответствующую функцию.

---

## 3. Безопасность

### 3.1 Режимы аутентификации (`cc/openapi/base.yaml:23-56`)

| Режим | Заголовки | Маршруты | Ошибки |
|---|---|---|---|
| `club` | `X-Club-Key` | `POST /agents/register` | `401 reason=clubKey` |
| `none` | refresh-токен в теле | `POST /agents/refresh` | `401 expired\|revoked\|reused` |
| `agent` | `Authorization: Bearer <JWT>` + `X-Timestamp` + `X-Signature` | `/agents/{pcId}/*`, `/pcs/*`, `/sessions/current`, `/sessions/{id}/events`, `/games*`, `/tariffs`, `/updates/*`, `/auth/login\|guest\|qr/*`, `/anticheat/report`, `/sessions` (offline replay, §5.11) | `401 expired\|invalid\|revoked\|signature\|clockSkew` |
| agent + необязательный user | как agent; `X-User-Token` учитывается, если валиден, а невалидный **игнорируется** (никогда не 401) | `/sessions/{id}/end` (сеанс должен принадлежать ПК токена, иначе `403 pcMismatch`), `GET /games` (user-токен только добавляет `lastPlayedAt`) | как agent |
| `user` | agent + `X-User-Token` | `/users/*` (включая `game-settings`), `/wallet/{userId}/balance`, `/auth/logout`, `/sessions` (кроме offline replay), pause/resume/extend | `401 reason=userToken problem=invalid\|expired\|boundElsewhere\|revoked` |
| `staff` | `Authorization: Bearer <staff token \| ck_…>` | `/admin/*` (кроме `POST /admin/login`) | `401 reason=invalid`; `403 reason=ownerOnly` |

- **`details.reason` обязателен в каждом 401.** Агент на любой 401, кроме `clockSkew` и `userToken`, делает refresh
  (`ServerClient.cs:750-789`).
- **`pcMismatch`.** Для путей `/agents/{pcId}/*` и тел с `pcId` проверяется равенство с `sub` токена, иначе
  `403 pcMismatch`.
- **`notOwner`.** Для путей `/users/{userId}` и `/wallet/{userId}` проверяется равенство с владельцем user-токена,
  иначе `403 notOwner`. User-токен должен быть привязан к ПК из agent-токена, иначе `401 userToken
  problem=boundElsewhere`.
- **Удалённый ПК** (`pcs.deleted_at`) — `401 revoked` на всех agent-маршрутах и на refresh, WS закрывается `4401`.
  Heartbeat никогда не отвечает 404.

### 3.2 Регистрация, JWT, refresh

Порт `srv@1c68cc8:src/Club.Server/Auth/*` и `srv/TokenService.cs`.

**Регистрация по HWID и ключу клуба:**

1. `X-Club-Key` сравнивается в постоянном времени: SHA-256 обоих значений, затем `FixedTimeEquals`
   (`srv/TokenService.cs:141`). Проверяются `EnrollmentKey` и `PreviousEnrollmentKey` — это льготный период ротации:
   агенты до 1.0.18 перерегистрируются каждое утро.
2. HWID уже известен в этом клубе → тот же `pcId`, новые токены, новый `signingSecret` (32 байта),
   `credentials_version += 1`, старые refresh-токены удаляются. Статус, одобрение и открытый сеанс не меняются.
   Ключ клуба и HWID только называют ПК: оба доступны игроку за ПК (`agent.json` читают все пользователи, HWID — хеш
   аппаратных данных, до 1.0.18 он ещё и писался в журнал агента целиком). Поэтому одобренный ПК, которому
   секрет уже выдан, получает новые данные, лишь доказав, что держит этот секрет (D-78, `Agents:RegisterProof`):
   - доказательство — подпись регистрации текущим `signingSecret` по §3.3 (`X-Timestamp`, `X-Signature` над
     `/api/v1/agents/register` и телом; окно ±`SignatureWindowSec`; повтор кортежа не засчитывается). Секрет зависит от HWID
     в теле, поэтому middleware только читает подпись, а проверяет её `PcRepository.RegisterAsync`;
   - доказательство верно → всё как выше, но секрет **сохраняется**: потерянный ответ агент повторит с тем же доказательством;
   - доказательства нет или оно неверно: `audit` (по умолчанию) — как выше и Warning в логе; `enforce` — ничего не
     пишется (инвентарь, версия агента, `cv`, refresh-токены, сокет как были), ответ `403 forbidden pendingApproval` с
     `pcId`. Исключение — окно владельца: `PATCH /admin/pcs/{pcId} {maintenance:true}` ставит `pcs.reenroll_until = now +
     Agents:ReenrollWindowMin`, и пока оно открыто, офлайн-ПК (нет сокета и heartbeat старше `OfflineAfterSec`, как в
     §6.6) получает новые данные. Любые новые данные и `maintenance:false` окно закрывают; авто-обслуживание здоровья
     (§8) его не открывает. Порядок для владельца при переустановке или переливке образа — `docs/server/PILOT.md` §3;
   - `off` — как выше, подпись не смотрится;
   - первые данные после одобрения (секрета ещё нет, D-7) доказательства не требуют.
3. HWID неизвестен:
   - сначала идентичность машины (D-110): живой ПК клуба, у которого с запросом общий MAC (`macAddress` и вне контракта
     `macAddresses`), — тот же ПК, если он `previousPcId` агента и регистрация подписана его секретом, или у него тот же
     `MachineGuid` Windows (вне контракта `machineGuid`), или он ждёт одобрения и другого `MachineGuid` у него нет. Он
     получает новый HWID и дальше идёт как известный (п. 2, с тем же доказательством D-78). Клон образа без sysprep
     делит `MachineGuid`, но не MAC, — это отдельный ПК;
   - иначе создаётся ПК со свободным номером (номер имени Windows, если свободен, иначе следующий; номер и имя у живых ПК
     уникальны, M0032) и `approved = Club:AutoApprovePcs`, `maintenance = !approved`. Если MAC общий с живым ПК, а
     доказать, что это он, нечем, новый ПК всегда pending и помечен `duplicate_of` того ПК: владелец объединяет или
     удаляет (раньше он получал номер того ПК — «два ПК с номером 17», D-110);
   - если ПК не одобрен → `403 forbidden {reason: pendingApproval, pcId}` (`frag/paths-agents.yaml:14-15`).
4. Прочие ответы: HWID принадлежит другому клубу сети → `409 conflict`; клуб отключён → `403 clubDisabled`.
5. Одобряет владелец через `PATCH /admin/pcs/{pcId} {maintenance:false}`, это ставит `approved=true`
   (OPEN_QUESTIONS L98). Молчаливого захвата свободного места, как в `mock/routes/pcs.ts:67-101`, нет.
6. Ответ: `{pcId, pc, accessToken, refreshToken, signingSecret(base64), expiresAt, serverTime, config}`.

**Access JWT:**

- RS256 через `JsonWebTokenHandler`, `MapInboundClaims=false`.
- Claims: `sub=pcId`, `club`, `hwid`, `role=agent`, `cv`, `iat`, `exp`, `jti`. `aud=club-agent`, `iss` из конфига.
- Валидация: `ValidAlgorithms=[RS256]`, skew 30 с через `TimeProvider`.
- Отзыв: claim `cv` должен совпадать с `pcs.credentials_version` (`srv/MachineAuthenticator.cs:28-33`).

**Refresh:**

- Непрозрачный токен: 32 байта в base64url; в БД хранится только SHA-256.
- Одноразовый: `UPDATE agent_refresh_tokens SET used_at=now() WHERE token_hash=$1 AND used_at IS NULL RETURNING`.
- Повторное использование → `cv += 1`, все refresh-токены ПК удаляются, ответ `401 reused`.
- Несовпадение `hwid` → `401 revoked`.
- `signingSecret` в v1 при refresh не ротируется: поле опционально, агент поддерживает ротацию атомарно
  (`ServerClient.cs:913-927`).
- Агент с 1.0.18 (D-78, `AgentCredentials`): при старте с истекающим access-токеном сначала refresh; регистрация — только
  если refresh отвергнут (401/403: `expired`, `reused`, `revoked`), и она подписана сохранённым секретом. Сетевая ошибка
  или 5xx — повтор refresh с backoff 3…60 с, без регистрации. `X-Server-Time` каждого ответа refresh и register задаёт
  смещение часов агента: подпись регистрации попадает в окно и на ПК с неверными часами.

**Ключ JWT:**

- PKCS#8 PEM в `Auth:SigningKeyPath`. При первом старте создаётся RSA-3072, права файла 600, `kid` = первые 16 hex
  от sha256(modulus) (`srv/TokenService` :116-128).
- Ротация — заменить PEM и перезапустить сервер. Все access-токены становятся `invalid`, агент один раз делает
  refresh; refresh-токены хранятся в БД и не затрагиваются. JWKS не нужен: токены проверяет только этот сервер.
- Runtime-папка `data/` (ключи, seed-JSON) целиком в `.gitignore`. Исходники не лежат в папке `data/` или `Data/`:
  на Windows это одна и та же папка, поэтому миграции живут в `Db/Migrations`. В продакшене `data/` — volume (S6).

`signing_secret` хранится в `pcs` открытым `bytea`: HMAC симметричен, иначе нельзя. Это отражено в README.

### 3.3 Подпись запросов HMAC

```
X-Signature = lowercase hex( HMAC-SHA256( base64decode(signingSecret),
              X-Timestamp + METHOD + raw request-target (с /api/v1 и query, без декодирования) + hex(SHA256(raw body)) ) )
```

- Тело буферизуется (`EnableBuffering`) до чтения. Пустое тело хешируется как `e3b0c442…b855`.
- Путь — сырой request-target (`IHttpRequestFeature.RawTarget`, `srv@1c68cc8 AgentAuthMiddleware.cs:139`).
  Прокси не должен переписывать путь.
- Окно ±`SignatureWindowSec`. Вне окна → `401 reason=clockSkew` и заголовок `X-Server-Time`.
- Нет подписи → `401 reason=signature problem=missing`; неверная → `problem=mismatch`. Сравнение
  `CryptographicOperations.FixedTimeEquals`.
- Подпись **обязательна** для режимов agent и user. Режима «только логировать», как в моке
  (`mock/index.ts:70-75`), нет.
- Тест-векторы из `cc/openapi/base.yaml:115-121` — первый юнит-тест S0.

**Правило повторов (решение по умолчанию).** Кортеж (`pcId`, `X-Timestamp`, `X-Signature`) может совпасть
легитимно: два одинаковых `GET` в одну секунду, повтор после refresh без ротации секрета, повторы старых агентов с
той же подписью (`cc/openapi/base.yaml:88-107`). Поэтому:

- `Auth:ReplayMode=Log` (по умолчанию): повтор кортежа **никогда** не отклоняется. `ReplayLog` (в памяти, TTL
  2×окно) пишет `LogInformation` для `POST`/`PATCH` без `Idempotency-Key`. Деньги защищены хранилищем
  идемпотентности (§7.1) и уникальными индексами.
- `Auth:ReplayMode=Reject` (включается только по решению владельца): отклоняются лишь `POST`/`PATCH` без
  `Idempotency-Key`, и только если кортеж уже завершился ответом не 5xx/408/429. Ответ `409 conflict
  details.reason=replay`, **никогда не 401** — на 401 агент сделал бы лишний refresh.
- `ReplayGuard` из `srv@1c68cc8` в режиме отказа по умолчанию **не** переносится.

### 3.4 Токены игрока

- `POST /auth/login` (`kind` = `password` | `card` | `token`) и `/auth/guest` выдают непрозрачный токен: 32 байта,
  в БД — SHA-256.
- Токен привязан к паре (user, pc). `UNIQUE(pc_id)` на `user_tokens`: новый вход на ПК вытесняет прежнего игрока.
  TTL — `Auth:UserTokenHours`. Refresh пользовательского токена не существует (`ServerClient.cs:929-930`).
- Пароли игроков хранятся как `pbkdf2$210000$<salt b64>$<hash b64>` (PBKDF2-SHA256, соль 16 байт, хеш 32 байта,
  `Rfc2898DeriveBytes.Pbkdf2`). Тот же формат у `offlineHash`, который агент проверяет сам
  (`OfflineSessionStore.cs:65, 796-802`).
- `offlineHash` вычисляется **заново** из присланного пароля с новой солью, только для `kind=password` и только
  при `Club:OfflineLogin`. Серверный хеш наружу не отдаётся.
- Unlock-PIN профиля (4–6 цифр) хранится тем же PBKDF2.
- `kind`: `password` — username + пароль; `card` — `users.card_id` без учёта регистра; `token` — в контракте нет
  операции, которая выпускала бы такие токены, поэтому в v1 всегда `401 badCredentials`; `qr`/`guest` в
  `/auth/login` → `400 validation field=kind reason=enum` (для них отдельные операции).
- `403` при входе: `banned` — `users.banned` или `client_profiles.blacklisted`; `ageRestricted {from, to}` —
  несовершеннолетний по `users.birth_date` (D-107) в запретные часы `limits.minorCurfew`…`minorCurfewEnd` по местному
  времени клуба (D-108; без даты рождения вход разрешён — чтобы указать её); `zoneNotAllowed` в v1 не
  отдаётся (модели «зона только для роли» нет); `pcMismatch` — `pcId` тела ≠ `sub`. `409 conflict
  reason=activeSessionElsewhere {pcId, pcName}` — открытый сеанс пользователя на другом ПК. `403 forbidden
  reason=pcOccupied` (касса, часть 2, D-26) — на ПК открыт сеанс **другого** игрока: иначе resync сеанса раз в 30 с
  разблокировал бы рабочий стол под чужим именем. Так отказывают все входы (пароль, карта, «Гость»).
- Вход, открытие и завершение сеанса кассой на одном ПК идут по очереди: транзакция входа берёт
  `pg_advisory_xact_lock` ПК (`AdvisoryLocks.PcAsync`, D-27), затем читает открытый сеанс ПК и только потом выдаёт
  токен. Завершение кассой берёт ту же блокировку до строки сеанса: вход того же игрока в этот момент ждёт его и
  видит уже закрытый сеанс, а не выдаёт токен рядом с удалением (иначе киоск показал бы закончившийся сеанс). Тик,
  выводящий временного гостя, берёт её без ожидания (`pg_try_advisory_xact_lock`: строку сеанса он уже держит) и при
  занятой блокировке оставляет сеанс следующему тику.
- «Гость» (`/auth/guest`) сначала смотрит открытый сеанс ПК: гость, которого посадила касса (`origin='cashier'`,
  `created_by_staff_id`, `users.transient`, D-25), входит в **этот** сеанс, даже при `Club:GuestLogin=false`; любой другой
  сеанс — `403 pcOccupied`; иначе — новый временный гость, как раньше (`403 guestDisabled`, если выключено). Всё в
  транзакции входа, так что отказ не оставляет учётки.
- Успешный вход отзывает прежний user-токен этого ПК и возвращает открытый сеанс этого пользователя на этом ПК.
- `badCredentials`: `401` с `details.attemptsLeft`. Неудачи считаются по имени (`lower(username)` сети), известному
  или нет: `attemptsLeft` не выдаёт, какие логины существуют. Агент повторяет 401 после refresh с тем же `X-Trace-Id`
  (N2): **первый** повтор trace-id бесплатный, каждый следующий считается. Блокировка после 5 неудач за 15 мин:
  `attemptsLeft=0`, дальше тот же 401 до конца окна. Попытки по одному имени идут по очереди
  (`pg_advisory_xact_lock`): параллельные догадки не проходят проверку счётчика разом.
- Карта (D-75): номер напечатан на карте, номера партии идут подряд, а киоск принимает любую клавиатуру — неверные карты
  считаются так же, но по ПК (`login_failures.username = 'card:<pcId>'`, имя игрока такой формы не бывает): 5 за 15 мин —
  `attemptsLeft=0` даже для привязанной карты на этом ПК до конца окна. Другие ПК и пароль на этом ПК не затронуты.
  Верная карта счётчик не сбрасывает: иначе своя карта давала бы угадывающему новые четыре попытки.
- Отзыв: смена пароля кассиром (OQ-24), блокировка или бан. Токены удаляются, агенту уходит push
  `userRevoked {userId, reason}`. `logout` токен этого ПК удаляет **без** push: агент считает `userRevoked`
  принудительным отзывом и показал бы после обычного выхода «срок входа истёк».
- Касса, часть 2 (D-28, D-29): завершение сеанса кассой выводит его игрока с этого ПК при любой роли (токен
  (user, pc) удаляется в той же транзакции, `userRevoked reason=sessionEnded` — после команды `endSession`); тик делает
  то же для временного гостя, когда время вышло или кончился лимит постоплаты. Открытие сеанса кассой удаляет токен
  **другого** игрока на этом ПК, `userRevoked reason=seatTaken` уходит до push сеанса.

### 3.5 Персонал, роли, ключ API

- `POST /admin/login {pin}` → непрозрачный токен (32 байта, в БД SHA-256), срок скользящий 12 ч, абсолютный 7 д.
- PIN хранится как `HMAC-SHA256(pepper, pin)`. Хеш детерминирован и индексируется: вход идёт по одному PIN, поэтому
  bcrypt не подходит. `UNIQUE(network_id, pin_hmac)`, уникальность проверяется и при `PATCH` (`400 reason=taken`).
- Каждый запрос проверяет `staff.active`. Деактивация сразу убивает все токены сотрудника. Новый PIN (`adminUpdateStaff`)
  отзывает остальные токены сотрудника, кроме токена самого запроса, и токен входа со старым PIN, шедшего в тот же момент
  (вход читает строку сотрудника `FOR SHARE`): кто узнал старый PIN, выходит везде (D-77). Кроме ключа API: владелец читает
  `ck_` в кассе, и смена PIN его не отзывает — если мог утечь PIN владельца (например, пока он лежал в `Club__OwnerPin`),
  после смены PIN смените и ключ (`adminRotateApiKey`).
- Первый владелец (D-77): при пустой `staff` — с `Club:OwnerPin` (4–8 цифр) или со случайным PIN в файле
  `Auth:OwnerPinPath` (в лог — только путь).
- Неверные PIN ограничены по клубу и источнику в базе (§3.6, D-76); касса шлёт с PIN свой `deviceId`, и браузер, где уже
  входили с верным PIN, считается отдельно от IP клуба. Деактивация, новый PIN и сброс PIN платформой снимают это доверие с
  браузеров, где сотрудник входил последним: уволенный кассир или тот, кто вошёл с утёкшим PIN, перебирает в лимите новых
  браузеров, а не касс.
- Роли `owner` | `cashier`. Owner-only маршруты перечислены в §11 (S4/S5). Поле `blacklisted` в
  `PATCH /admin/clients/{id}` тоже только для владельца (`x-owner-only-fields`). Нарушение → `403 reason=ownerOnly`.
- **`ck_…` = токен владельца** (`frag/paths-admin.yaml:7, 941, 984`). Действия записываются в аудит от
  синтетического сотрудника «API key». Ключ хранится в извлекаемом виде (`clubs.api_key` text), потому что
  `GET /admin/club/api-key` его возвращает; сравнение в постоянном времени.
- `ck_` **отдельный** от `X-Club-Key` агента (§12 D-6), поэтому его ротация не ломает регистрацию агентов.
  Область `ck_` — только `/api/v1/admin/*`: как `X-Club-Key` и на agent/user-маршрутах он не принимается, а
  enrollment-ключ не принимается как staff-токен. `POST /admin/club/api-key` делает прежний `ck_` недействительным
  сразу, без льготного периода. `POST /admin/logout` с `ck_` его не отзывает.
- Dev-токена `admin-dev-token` (`mock/routes/club.ts:63`) нет.
- `401` на `/admin/*` означает только проблему аутентификации: касса сбрасывает токен на любой 401
  (`apps/admin/src/api.ts:108-111`).

### 3.6 Rate limits (встроенный `Microsoft.AspNetCore.RateLimiting`)

| Лимитер | Ключ | Лимит | Ответ |
|---|---|---|---|
| agent | `sub` JWT | token bucket 600/мин, burst 100 | `429 rateLimited`, `Retry-After`, `details.retryAfterSec` |
| register/refresh | IP | 30/мин | то же |
| admin login | источник в клубе: доверенный браузер (`deviceId`) или IP (IPv6 — /64); клуб — отдельно все новые и все доверенные браузеры | 5 неудач за 900 с; 30 за 24 ч у новых браузеров клуба, 30 у доверенных (D-76) | то же + `details.scope` (`source` \| `club` \| `trusted`), и для верного PIN (нужна правка контракта, OQ-4) |
| player login | (user, pc) | см. §3.4 | `401 badCredentials attemptsLeft=0` |
| вход по карте | ПК | 5 неудач за 15 мин (§3.4, D-75) | `401 badCredentials attemptsLeft=0` |

### 3.7 Аудит

- **Действия персонала** пишутся в `audit_entries` (append-only, триггер). Это журнал `/admin/control`: staff,
  shiftId, userId, pcId, amount, detail, meta. Аудит пишется **после** валидации и в той же транзакции, что и
  действие. Мок пишет его до валидации (`mock/routes/admin.ts:258`). Лимита в 5000 записей нет.
- **Деньги** — в `ledger_entries` (append-only, §4.3).
- **События безопасности** пишутся в структурированный лог, без таблицы: регистрация, pendingApproval,
  refresh-reuse, несовпадение подписи, replay, неверный PIN, вход в кассу (Information). Неверные PIN ещё и считаются в
  `staff_login_failures` для лимитов; срабатывание клубного лимита — вебхук `suspicious` и `LogError` в Sentry (id клуба
  и счётчики, без PIN и адресов, D-76). Перерегистрация без доказательства (D-78) — Warning: отказ
  (`enforce`), выдача без доказательства (`audit`) или в окне владельца, с `pcId`, IP, `X-Agent-Version` и причиной
  `none | mismatch | clockSkew | replay`; заголовки подписи не пишутся.

### 3.8 CORS кассы (`cc/openapi` info §11)

- Только `/api/v1/admin/*`. Preflight `OPTIONS` → `204` **без** аутентификации для GET/POST/PUT/PATCH/DELETE.
- Origin из `Cors:AllowedOrigins` (точное совпадение), `Vary: Origin`; чужой origin — без CORS-заголовков.
- `Access-Control-Allow-Headers: Authorization, Content-Type, Idempotency-Key`;
  `Access-Control-Expose-Headers: ETag, X-Trace-Id, X-Server-Time, Retry-After`.
- CORS-заголовки ставятся и на ответы с ошибкой (401/403/4xx/5xx), иначе касса не прочитает конверт.
- `Content-Type: application/json` на GET/DELETE без тела принимается (касса шлёт его всегда).
- Каждый успешный admin-ответ имеет JSON-тело (`res.json()`, `apps/admin/src/api.ts:114`): без результата —
  `{ok:true}`; голого 204 нет. Успех — 200, кроме `POST /admin/sessions` → 201.

---

## 4. Модель данных

Стиль club-server (`srv/Data/Migrations/M0001_Agents.cs`):

- сырой SQL в FluentMigrator, у каждой миграции есть `Down`;
- snake_case, `text` + `CHECK` вместо PG enum, `timestamptz` в UTC, усечённый до мс;
- id — `uuid` (`Guid.CreateVersion7()`), кроме id, которые создаёт касса (`text`);
- деньги — `bigint` тиёнов, валюта `UZS` (CHECK).

### 4.1 Мультиарендность

- Таблица `networks` содержит клубы (`clubs`).
- **Уровень сети:** `users`, `wallets`, `ledger_entries`. Один кошелёк игрока действует во всех клубах
  (`mock/network.ts:1-6, 278-279`).
- **Уровень клуба:** `club_id` в каждой физической или конфигурационной строке. Составные FK `(club_id, x_id)`
  не дают ссылаться на объекты другого клуба.
- Клуб берётся из контекста аутентификации: claim `club` у агента, `staff.club_id` у персонала.
- Развёртывание v1 — одна сеть и один клуб (bootstrap из `Club:*`). RLS не используется.

### 4.2 Таблицы

Миграции: M0001 — ядро и агенты (S0/S1), M0002 — игроки, деньги и сеансы (S2), M0003 — каталог (S3), M0004 —
касса (S4), M0005 — остальное admin (S5), M0006 — платформа, M0007 — игры клуба, M0008 — касса, часть 2 (движения
наличных, кто закрыл смену, журнал по смене), M0009 — касса, часть 3 (продажи бара, товары кассы, вызовы администратора,
пересаженные сеансы; один раз включает сохранённый `features.callAdmin = false`, D-62).

| Таблица | Ключевые колонки | Ограничения / индексы | Миграция |
|---|---|---|---|
| `networks` | id, name, created_at | | M0001 |
| `clubs` | id, network_id, name, city, address, time_zone (default `Asia/Tashkent`), currency (`UZS`), enrollment_key_hash bytea, prev_enrollment_key_hash bytea NULL, api_key text NULL, settings jsonb (AdminClubSettings без `promoCodes`/`automation`/`webhooks`, `apiKey`, `events`), health_settings jsonb (`AdminHealthSettings` — в AdminClubSettings его нет), settings_version int, config_version int, catalog_version int, policy jsonb, policy_version int, disabled bool, created_at, updated_at | CHECK currency='UZS' | M0001 |
| `pcs` | id, club_id, number, name, zone, x, y, device_kind (`pc\|console\|vr\|other`), hwid NULL, mac_address NULL (нормализованный lower-case с двоеточиями), machine_name, ip_address, approved bool, maintenance bool, credentials_version int, signing_secret bytea, agent_version, shell_version, last_heartbeat_at NULL, last_heartbeat jsonb NULL (runningGames, offlineQueue, shellConnected, …), hardware jsonb NULL, created_at, updated_at, deleted_at NULL, reenroll_until NULL (M0011, окно перерегистрации, D-78) | `UNIQUE(club_id,id)`; `UNIQUE(club_id,number) WHERE deleted_at IS NULL AND approved` (место держит только одобренный ПК: ожидающий одобрения может нести предзаполненное место заменяемого ПК, §3.2/§9, такой ПК всегда создаётся pending; одобрение на занятое место → 409); `UNIQUE(hwid) WHERE hwid IS NOT NULL AND deleted_at IS NULL` (HWID уникален в пределах всей сети, иначе 409); `number BETWEEN 1 AND 9999` | M0001 |
| `agent_refresh_tokens` | token_hash bytea PK, pc_id FK ON DELETE CASCADE, cv int, expires_at, used_at NULL, created_at | | M0001 |
| `agent_commands` | id (`uuidv7()` PostgreSQL 18: монотонен внутри миллисекунды, так что «от старых к новым» = `ORDER BY created_at, id` сохраняет порядок постановки), club_id, pc_id, name, payload jsonb NULL, issued_by_staff_id NULL, supersedes uuid NULL, created_at, expires_at NULL, delivered_at NULL, acked_at NULL, ack jsonb NULL, superseded_at NULL | `INDEX (pc_id, created_at) WHERE acked_at IS NULL AND superseded_at IS NULL` | M0001 |
| `pc_metrics` | pc_id, at, data jsonb | PK (pc_id, at); чистка по `Telemetry:RetentionDays` | M0001 |
| `telemetry_events` | id bigint identity, club_id, pc_id, kind text, at, data jsonb, received_at | `INDEX (club_id, received_at)`; чистка 30 д | M0001 |
| `staff` | id, network_id, club_id, name, role (`owner\|cashier`), pin_hmac bytea, active, created_at, updated_at | `UNIQUE(network_id, pin_hmac)` | M0001 (для bootstrap) |
| `staff_tokens` | token_hash PK, staff_id, club_id, created_at, last_used_at, expires_at, revoked_at NULL | | M0001 |
| `staff_login_failures` | id identity, club_id (без FK: `Guid.Empty` — неизвестный код или выключенный клуб), source (`net:<IPv4 или /64>` \| `dev:<base64url SHA-256 deviceId>`), trusted, alerted (неудача, после которой ушло оповещение), at | INDEX (club_id, source, at), (club_id, trusted, at); чистка старше окон (D-76) | M0010 |
| `staff_devices` | club_id FK, device_hash bytea (SHA-256 `deviceId`), last_staff_id NULL (FK, ON DELETE SET NULL), first_login_at, last_login_at | PK (club_id, device_hash); чистка старше `PinDeviceTrustDays` (D-76) | M0010 |
| `users` | id, network_id, username, display_name, avatar_url NULL, role (`guest\|member\|vip\|admin`), locale (`en\|ru\|uz`), flags text[], password_hash NULL, unlock_pin_hash NULL, card_id NULL, banned bool, transient bool (гость), created_at, last_seen_at, deleted_at NULL; gender NULL (M0029, D-104); birth_date date NULL (M0031, D-107) | `UNIQUE(network_id, lower(username))`; `UNIQUE(network_id, lower(card_id)) WHERE card_id IS NOT NULL`; CHECK birth_date ≥ 1900-01-01 | M0002 |
| `user_tokens` | token_hash PK, user_id, pc_id, created_at, expires_at | `UNIQUE(pc_id)` | M0002 |
| `login_failures` | network_id, username (lower), trace_id uuid, attempts, at | PK (network_id, username, trace_id); неудача = `greatest(attempts − 1, 1)` (§3.4) | M0002 |
| `qr_logins` | token_hash PK, club_id, pc_id, user_id NULL, created_at, expires_at, confirmed_at NULL, consumed_at NULL | | M0002 |
| `client_profiles` | club_id, user_id, group_id text NULL, note, blacklisted, phone, birth_year NULL, updated_at | PK (club_id, user_id) | M0002 |
| `wallets` | user_id PK, network_id, currency, main_balance bigint, bonus_balance bigint (бонусный счёт, D-106; до M0030 — 0), lifetime_spent bigint ≥0, version bigint, updated_at | CHECK bonus ≥ 0 | M0002 |
| `ledger_entries` | id (= `Transaction.id`), op_id, user_id, network_id, club_id, type (`topUp\|charge\|refund\|bonus\|purchase\|adjustment`), amount bigint ≠0 со знаком, balance_after bigint, method NULL (`cash\|card\|payme\|click\|uzum`), description, ref NULL, session_id NULL, shift_id NULL, staff_id NULL, pc_id NULL, overdraft bool, meta jsonb (quote), created_at; owner_op bool (M0028); account (`main\|bonus`, M0030, D-106; `balance_after` — остаток своего счёта) | индексы (user_id, created_at DESC), (club_id, created_at), (shift_id), (session_id); триггер append-only; CHECK бонусная строка — без method, только bonus\|charge\|refund\|adjustment (M0030) | M0002 |
| `tariffs` | id, club_id, name, price_per_hour bigint, min_minutes, max_minutes NULL, zones text[], time_windows jsonb, is_package, package_minutes NULL, package_price NULL, created_at, updated_at, deleted_at NULL | CHECK пакет ⇒ оба поля; soft delete | M0002 |
| `sessions` | id, club_id, pc_id, user_id, tariff_id, state (`active\|paused\|locked\|ending\|ended`), is_prepaid, origin (`kiosk\|cashier\|offline`), started_at, ended_at NULL, end_reason NULL, purchased_sec, used_before_sec, running_since NULL, paused_at NULL, ends_at NULL, last_transition_at, price_per_hour_snapshot bigint, day_pct, discount_pct, discount_reason NULL, charged_total, refunded_total, warnings_sent int[], created_by_staff_id NULL, client_session_id NULL, agent_reported jsonb NULL (secondsUsed/endedAt для аудита), created_at, updated_at | `UNIQUE(pc_id) WHERE state<>'ended'`; `UNIQUE(user_id) WHERE state<>'ended'`; `INDEX(ends_at) WHERE is_prepaid AND state IN ('active','locked','ending')`; FK (club_id,pc_id), (club_id,tariff_id) | M0002 |
| `session_events` | id identity, session_id, club_id, source (`agent\|server\|staff`), type, at, received_at, data jsonb, applied bool | `UNIQUE(session_id,type,at) WHERE source='agent'`; `session_events_server (session_id, type) WHERE source <> 'agent'` (M0009: пересадка `staff`/`moved` с `data {fromPcId, toPcId, staffId, secondsUsed}` и `offlineTimeout`); append-only | M0002 |
| `idempotency_keys` | principal, method, path, key uuid, request_hash bytea, status_code, response jsonb NULL, created_at | PK (principal, method, path, key); INDEX(created_at) | M0001 |
| `games` | id, club_id, title, settings_paths text[] NULL, data jsonb (DTO `Game`), updated_at, deleted_at NULL | | M0003 |
| `launch_reports` | id, club_id, pc_id, game_id, user_id NULL, session_id NULL, phase, started_at, data jsonb, created_at | `UNIQUE(session_id, phase, started_at)` | M0003 |
| `anticheat_reports` | id, club_id, pc_id, data jsonb, at | составной FK на pcs; пишут WS `anticheatViolation` (S1) и REST (S3) | M0001 |
| `shifts` | id, club_id, staff_id, staff_name, opened_at, closed_at NULL, opening_cash, closing_cash NULL, expected_cash NULL, totals jsonb NULL; closed_by_staff_id NULL, closed_by_name NULL (M0008) | `UNIQUE(club_id) WHERE closed_at IS NULL` | M0004 |
| `audit_entries` | id, club_id, at, staff_id, staff_name, shift_id NULL, action, user_id NULL, pc_id NULL, amount bigint, detail, meta jsonb | INDEX (club_id, at DESC), (club_id, staff_id, at DESC); `audit_entries_shift (shift_id, at DESC, id DESC) WHERE shift_id IS NOT NULL` (M0008, лента операций); append-only | M0004 |
| `cash_movements` | id, club_id, shift_id, staff_id, staff_name, kind (`in\|out`), amount bigint > 0, reason_code (`change\|collection\|expenses\|other`), note NULL (1–200; для `other` ≥ 3), created_at | INDEX (shift_id, created_at); append-only (триггеры UPDATE/DELETE/TRUNCATE); без составного FK (club_id, shift_id): у `shifts` нет `UNIQUE(club_id, id)`, смену берёт эндпоинт из клуба сотрудника | M0008 |
| `promo_codes` | id, club_id, code, kind (`bonus\|discountPct`), value, uses_left NULL, used, expires_at NULL, created_at, deleted_at NULL | `UNIQUE(club_id, upper(code)) WHERE deleted_at IS NULL` | M0005 |
| `promo_redemptions` | promo_code_id, user_id, op_id, staff_id, redeemed_at | PK (promo_code_id, user_id) | M0005 |
| `products` | id, club_id, title, category, price, image_url, in_stock, stock_qty NULL ≥0, tags text[], created_at, updated_at, deleted_at NULL; source (`seed\|desk`, M0009), deleted_by NULL (`seed\|desk`, M0009) | seed удаляет только `source='seed'` и возвращает только удалённое им самим (`deleted_by` `seed` или NULL, D-58) | M0005 |
| `shop_sales` | id (продажа — `saleId` кассы; аннулирование — серверный), club_id, shift_id, staff_id, staff_name, kind (`sale\|void`), void_of NULL, user_id NULL, pc_id NULL, method (`cash\|card\|payme\|click\|uzum\|balance`), total bigint > 0, ledger_id NULL (строка `purchase` продажи с баланса и её отмены), reason_code NULL (`mistake\|returned\|defect\|other`), note NULL (1–200; для `other` ≥ 3), created_at | `shop_sales_one_void UNIQUE(void_of) WHERE void_of IS NOT NULL`; INDEX (shift_id, created_at), (club_id, created_at); FK (club_id, pc_id); CHECK void ⇔ void_of ⇔ reason_code, `balance` ⇒ user_id, `balance` ⇔ ledger_id; append-only | M0009 |
| `shop_sale_lines` | sale_id, line (1–20), product_id, title, qty (1–99), price | PK (sale_id, line); INDEX (product_id); append-only (название и цена — на момент продажи) | M0009 |
| `admin_calls` | id, club_id, pc_id, pc_name, pc_number, user_id NULL, user_name NULL, category (`help\|technical\|order\|other\|problem`), message NULL (1–2000), source (`direct\|telemetry\|report`), at (время кнопки по часам ПК), received_at, status (`open\|acked\|resolved`), repeat bool, acked_at/acked_by_staff_id/acked_by_name NULL, resolved_at/resolved_by_staff_id/resolved_by_name NULL | `UNIQUE(pc_id, at)` (вызов и его копия из телеметрии — один); `admin_calls_live (club_id, received_at DESC) WHERE status <> 'resolved'`; INDEX (pc_id, received_at DESC); FK (club_id, pc_id); изменяемая — статус меняется, каждое изменение в журнале | M0009 |
| `automation_rules` | id text, club_id, name, enabled, trigger jsonb, action jsonb, fired int, last_fired_at NULL | PK (club_id, id) | M0005 |
| `rule_firings` | club_id, rule_id, target_key, fired_at | PK (club_id, rule_id, target_key) | M0005 |
| `webhooks` | id text, club_id, url, events text[], enabled, last_status NULL, last_at NULL | PK (club_id, id) | M0005 |
| `webhook_outbox` | id identity, club_id, webhook_id, payload jsonb, attempts, next_at, sent_at NULL | INDEX(next_at) WHERE sent_at IS NULL | M0005 |
| `health_tickets` | id, club_id, pc_id, kind, severity, status (`open\|inWork\|resolved`), issues jsonb, note NULL, put_maintenance bool, created_at, updated_at, resolved_at NULL | `UNIQUE(pc_id, kind) WHERE status<>'resolved'` | M0005 |

**Что не хранится, а выводится:**

- `PcStatus` (§6.6) и `Pc.currentSessionId` — из индекса открытых сеансов. Мок хранит оба поля отдельно, и они
  расходятся (`mock/routes/session.ts:215-216`).
- `UserStats`:
  - часы и число сеансов — из `sessions`;
  - `spent` = `lifetime_spent`;
  - `favoriteGames` — из `launch_reports`;
  - `rank` — по `lifetime_spent`.
- `AdminClient.visits` — число сеансов; `AdminClient.spent` = `lifetime_spent`; `level`/`levelName` — из
  `settings.loyalty`; `bonus` = `bonus_balance` (D-106); `telegram` не хранится и не отдаётся (`x-prohibited`).
- `Game.lastPlayedAt` — `max(started_at)` успешных `launch_reports` фазы `launch` для (user, game).
- `User.balance` — из `wallets`; `User.loyaltyLevel`/`loyaltyPoints` — §5.13 п. 5.
- Число офлайн-обрывов ПК за сутки (issue `unstable` в здоровье) — из `telemetry_events kind='pcOffline'`, которые
  пишет `PcStatusWorker` (§6.6).
- Достижения — `[]`.

Групп, бонусных порогов, happy hours, уровней лояльности, баннеров и т.п. в отдельных таблицах нет: всё это лежит в
`clubs.settings` jsonb и валидируется JSON-схемой контракта. Исключение — массивы с серверными счётчиками:
`promoCodes` → `promo_codes`, `automation` → `automation_rules`, `webhooks` → `webhooks`. `PATCH /admin/club` с таким
ключом синхронизирует таблицу по `code`/`id` в одной транзакции (новые — insert, пропавшие — soft delete / delete),
но счётчики (promo used/usesLeft, fired/lastFiredAt правил, lastStatus/lastAt вебхуков) из тела игнорирует
(OQ-12); `GET /admin/club` собирает документ обратно. Константа `events` (8 значений) не хранится.

### 4.3 Леджер (деньги)

- Операция — одна транзакция БД:
  1. `SELECT … FROM wallets WHERE user_id=$1 FOR UPDATE`;
  2. проверки;
  3. `INSERT ledger_entries` (1..n строк с общим `op_id`, `balance_after` берётся из заблокированной строки);
  4. `UPDATE wallets` (`version+1`, `lifetime_spent`).
- Единственная точка записи — `Wallet/Ledger.cs`. Pushes и вебхуки уходят **после** commit.
- Баланс — это кеш суммы по леджеру. Тест в CI (и ночная проверка в `MaintenanceWorker`) сверяет
  `main_balance = SUM(amount)`. Исправления — только строками `adjustment`; `UPDATE` и `DELETE` запрещены триггером.
- Отрицательный `main_balance` допускается только в двух случаях, со строкой `overdraft=true`: расчёт постоплаты при
  завершении и офлайн-реплей (сеанс или событие `extended`). Во всех остальных случаях — `402 insufficientFunds
  {required, available}`.
- `lifetime_spent` += |charge|, |purchase| и −= refund. Мок возвраты не учитывает (`mock/club.ts:419-427`).
- **Смена:** каждая строка получает `shift_id` открытой смены. Писатель берёт `SELECT id FROM shifts … FOR SHARE`,
  закрытие берёт `FOR UPDATE`, так что строка не попадёт в смену после подсчёта Z-отчёта. Строка, пришедшая во время
  закрытия, ждёт его и получает `shift_id NULL`, как строка без открытой смены (её учитывает флаг `noShift`, S5).
- **X/Z-отчёт:** суммы по `shift_id` с группировкой по type/method. Регулярки по описанию, как в `mock/club.ts:689`,
  нет. С кассой, часть 2 (D-41) ожидаемую наличность считает только сервер (`ShiftEndpoints.Expected`):
  `expectedCash = opening_cash + (Σ topUp cash − apiCash) + cashIn − cashOut − payouts`, где `apiCash` — наличные
  пополнения ключом API клуба (`staff_id IS NULL`: метод по умолчанию `cash`, а в ящик они не попадали), `cashIn`/`cashOut`
  — `cash_movements` смены, `payouts` — выдачи гостям. Отдаётся в `GET /admin/shift` (`expectedCash`), в
  `history[].expectedCash` (колонка `shifts.expected_cash`) и при закрытии. С кассой, часть 3 (D-57) к ней прибавляется
  `shopByMethod.cash` — наличные продажи бара смены за вычетом их аннулирований.
- **Выдача гостю наличными** (D-37): строка `adjustment` с отрицательной суммой и `method='cash'` (CHECK M0002 её
  допускает), `ShiftRequired`; в X/Z — `payouts`. Других строк `adjustment` с методом сервер не пишет.
- **Бар** (касса, часть 3, D-52, D-56): продажа за деньги способом оплаты (наличные, карта, Payme, Click, Uzum) — только
  строки `shop_sales`/`shop_sale_lines`, кошелёк и леджер не трогаются (как `cash_movements`: `ledger_entries.user_id`
  обязателен). Продажа с баланса — строка `purchase` на −total (`ShiftRequired`, `ref` = `saleId`, `meta {saleId,
  lines}`), в долг никогда (`allowOverdraft=false`, лимит долга клиента к товарам не применяется) и не дальше того, что ещё
  спишет открытая постоплата (D-55). Её аннулирование — строка `purchase` на **+total** (никогда не `refund`: возвраты в
  отчётах считаются временем, суммируются в `refunds` X/Z и поднимают сумму к выдаче гостю), она попадает в открытую
  смену и уменьшает `lifetime_spent`. X/Z: `shop` = −Σ `purchase` смены + продажи способами − их аннулирования;
  `shopByMethod {cash, card, payme, click, uzum, balance}` по `shop_sales.shift_id` (часть `balance` может быть
  отрицательной в смене, аннулировавшей продажу прошлой смены), `shopVoids` и `shopVoidCount`.
- **Провод:** `Transaction {id, userId, type, amount:Money, balanceAfter:Money, description, createdAt, ref}`
  (`cs/src/ClubShell.Contracts/Wallet/Transaction.cs`).
- **Валюта:** только `UZS`; любая другая во входе → `400 validation reason=unsupported` (OPEN_QUESTIONS L63).

### 4.4 Конкурентность

`READ COMMITTED`, явные блокировки строк, инварианты — уникальными индексами; `SERIALIZABLE` не используется.

- **Порядок блокировок** (глобальный, против дедлоков; D-47 — как на самом деле, D-69 — с кассой, часть 3): строка
  идемпотентности → advisory-блокировки ПК (`pg_advisory_xact_lock(hashtextextended('pc:'||id, 0))`: открытие и
  завершение сеанса кассой и вход игрока — одна, D-27; пересадка — обоих ПК, массовая перезагрузка с `includeBusy` — занятых
  ПК, **всегда по возрастанию id и до любой блокировки строки**; тик берёт её после строки сеанса и только `try`, без
  ожидания) → `shop_sales` (аннулируемая продажа, `FOR UPDATE`) → `sessions` (`FOR UPDATE`, мутации) → `wallets` →
  `products` (по id) → `shifts` (`FOR SHARE`; берёт `Ledger` сразу после кошелька; сильная — последней) → `pcs FOR KEY
  SHARE` / вставка сеанса (открытие кассой с оплатой: `CreateAsync` после пополнения) → `user_tokens`. `SET LOCAL
  lock_timeout = '10s'`. Продажа с баланса: кошелёк (`FOR UPDATE OF w`), товары, смена `FOR SHARE` (в `Ledger`); продажа
  способом: товары, затем `LockOpenShiftAsync(strong:false)`, кошелька нет. Аннулирование наличной продажи: строка
  продажи, товары, сильная блокировка смены — после неё ничего. Массовая команда (D-132): блокировки занятых ПК, затем
  сразу все их открытые сеансы (по id) и все кошельки этих сеансов (по id), и только потом расчёт каждого
  (`SettleAsync` берёт смену) и вставка `agent_commands`. Тик и ночной запрет — одна транзакция на сеанс.
- **Сильная блокировка смены.** Закрытие берёт `shifts FOR UPDATE`, изъятие наличных и выдача гостю — `FOR NO KEY
  UPDATE` (ждёт всех писателей с `FOR SHARE` и другое изъятие, но не мешает `KEY SHARE` проверкам FK, которые делают
  вставки журнала). Правило: транзакция со сильной блокировкой смены **после неё ничего не блокирует**; выдача и
  `settleDebt` берут её только после своего единственного кошелька, и никто не блокирует другой кошелёк после смены.
  Открытие постоплаты берёт смену `FOR SHARE` последней (D-32): строк леджера у него нет, а без блокировки его запись
  журнала могла бы проскочить закрытие и получить `shift_id NULL` (флаг `noShift` на 0 денег).
- **Гонки создания сеанса** (киоск/касса/реплей, два ПК одного игрока) — частичные уникальные индексы
  `sessions_open_pc/user`; `unique_violation` → `409 sessionAlreadyActive`.
- **Мутации сеанса** (pause/resume/extend/end/events/тик/касса) — `FOR UPDATE` на строке сеанса, затем проверка
  состояния; тик — `SKIP LOCKED`.
- **Промокод** — один атомарный `UPDATE promo_codes SET uses_left=uses_left-1, used=used+1 WHERE … AND (uses_left IS
  NULL OR uses_left>0) AND (expires_at IS NULL OR expires_at>now()) RETURNING` + `INSERT promo_redemptions` (PK
  (promo, user) → `400 reason=exhausted` при повторе клиентом).
- **Склад** — `UPDATE products SET stock_qty = coalesce(stock_qty,0) + $n …` атомарно, `CHECK stock_qty ≥ 0`. Продажа
  бара (D-54) — по одному условному `UPDATE … SET stock_qty = stock_qty − q WHERE … AND in_stock AND category <> 'time' AND
  (stock_qty IS NULL OR stock_qty >= q)` на строку, по id товара; 0 строк — `409 outOfStock {productId, available}` и откат
  всей корзины; `in_stock` продажа не пишет никогда. Два кассира, продающие последнюю единицу, — 201 и 409.
- **Продажа бара один раз** — `saleId` кассы и есть первичный ключ `shop_sales`: повтор под новым ключом — `409 saleExists
  {sale}` (гонка двух ключей решается PK в точке сохранения); одно аннулирование на продажу — `FOR UPDATE` строки продажи и
  `shop_sales_one_void`.
- **Денежные правила автоматизации** — `INSERT rule_firings … ON CONFLICT DO NOTHING` до зачисления; счёт визитов
  для `visitCount` не включает только что открытый сеанс (ошибка мока `mock/club.ts:439-441`).
- **PATCH `/admin/club`** — `FOR UPDATE` строки `clubs` + проверка `settings_version`; redeem промокода и PATCH
  сериализуются на этой же строке.
- **Refresh-токены** — одноразовое потребление `UPDATE … WHERE used_at IS NULL RETURNING` (§3.2).

---

## 5. Биллинг и сеансы (сервер — авторитет)

### 5.1 Цена — одна функция на все каналы

Каналы: создание и продление в киоске, открытие и продление кассой, `adminQuote`, офлайн-реплей, постоплата.

```
base    = tariff.is_package ? package_price : ceil(price_per_hour × minutes / 60)       -- = Tariff.PriceFor (cs/src/ClubShell.Contracts/Wallet/Tariff.cs:119-131)
local   = at в clubs.time_zone
dayPct  = local.date ∈ settings.pricing.holidays ? holidayPct : weekdayPct[local.dow, 0=Sun]
disc    = max(группа клиента, уровень лояльности(lifetime_spent), happy hour(pc.zone, local), 0)   -- без суммирования
total   = (base × dayPct × (100 − disc) + 500_000) / 1_000_000 × 100                      -- целочисленно, half-up до целого сума
```

- Формула совпадает с float-версией мока (`mock/club.ts:490-516`) на 691 920 комбинациях (скрипт domain-скаута).
- Первый тест S2 — e2e-кейс `console.spec.ts:84-148`: 12 000 сум/ч × 120 % × 70 % = 1 008 000 тиёнов; скидка группы
  staff 50 % побеждает happy hour 30 %.
- Промокод вида `discountPct` при redeem → `400 discountAtCheckout`: скидки на кассе в v1 нет.
- Округления (единые для всех каналов): база почасового тарифа — ceil до 1 тиёна; `total` — half-up до 100 тиёнов;
  минуты постоплаты — `ceil(sec/60)`; возврат — floor до 100 тиёнов; бонус порога пополнения — half-up до 100
  тиёнов (`frag/schemas-admin.yaml:903`). Бонус лояльности киоска из мока (`mock/routes/wallet.ts:59-64`) не
  переносится.

### 5.2 Проверка покупки (create и extend, киоск и касса одинаково)

Порядок проверок и ответы:

| # | Правило | Ошибка | Источник |
|---|---|---|---|
| 1 | ПК, пользователь, тариф существуют (тариф не удалён) | `404 what=pc\|user\|tariff` | mock admin.ts:104-127 |
| 2 | ПК не в maintenance | `403 policyDenied rule=pcMaintenance` | |
| 3 | Нет открытого сеанса у ПК или у пользователя (гарантирует уникальный индекс) | `409 sessionAlreadyActive {sessionId, pcId}` | |
| 4 | Не бан и не blacklisted (клуб) | `403 policyDenied rule=blacklisted` (касса) / `403 banned` (вход) | OQ-7 |
| 5 | Ночной запрет для несовершеннолетних (D-108): `limits.minorCurfewEnabled` (по умолчанию вкл.), возраст по `users.birth_date` на местную дату клуба, часы `limits.minorCurfew`…`limits.minorCurfewEnd` (22:00–06:00). Без даты рождения — как несовершеннолетний. Покупка игрока на ПК без даты рождения — отказ в любое время (D-107). Предоплата, которая ещё шла бы к началу запрета, — отказ с тем, что помещается | `403 rule=minorCurfew {from, to}` / `403 rule=birthDateRequired`; `400 minutes curfew {maxMinutes, from, to}` | `minors.ts` мока |
| 6 | Зона тарифа (без учёта регистра; пустая = все зоны) | `403 rule=tariffZone` | OQ-8 (касса тоже) |
| 7 | Окно времени тарифа по местному времени | `403 rule=tariffTime` | Tariff.cs:134-155 |
| 8 | Минуты: почасовой тариф с предоплатой — min..max при создании; сумма купленного ≤ max при продлении. Пакет — `minutes := package_minutes`. Постоплата минут не покупает: киоск их не шлёт, присланные игнорируются | `400 minutes required\|min\|max` | ≠ mock session.ts:286-290 |
| 9 | Постоплата запрещена гостю | `403 rule=postpaidNotAllowed` | |
| 10 | Средства: `available = main_balance` ≥ цене (кроме офлайн-реплея); постоплата — первая минута ≤ `main_balance + PostpaidCreditLimit` | `402 {required, available}` | |

### 5.3 Создание (`POST /sessions`, `adminOpenSession`)

Всё выполняется в одной транзакции с идемпотентностью (§7.1):

1. `INSERT sessions`. Уникальный индекс превращает гонку в `409` без окна check-then-insert.
2. **Предоплата:** `price = quote(now)` → списание (`charge`, `ref=sessionId`, `meta=quote`);
   `purchased_sec = minutes×60`; `running_since = started_at = now`; `ends_at` = начало + купленное.
3. **Постоплата:** `purchased_sec=0`; `day_pct`, `discount_pct` и `price_per_hour_snapshot` фиксируются из
   `quote(now)`.
4. `id = clientSessionId`, если такой id свободен.
5. После commit:
   - `sessionUpdated` → ПК, `walletUpdated` → пользователь (`pcStatusChanged` не шлётся: в AsyncAPI он
     `notImplemented`, касса опрашивает `/admin/overview`);
   - хуки автоматизации `sessionStarted` и `visitCount` (дедупликация через `rule_firings`);
   - вебхук `sessionOpened`;
   - аудит `sessionOpen` (касса).

Ответ: киоску — `201 Session`, кассе — `201 {session, charged, balance}`.

### 5.4 Часы

```
used(t)     = used_before_sec + (state ∈ {active, locked, ending} ? t − running_since : 0)
secondsUsed = used(now) (у завершённого — used(ended_at))
secondsLeft = prepaid ? max(0, purchased − used(now)) : −1
cost        = prepaid ? charged_total − refunded_total : quote_frozen(ceil(used/60))
endsAt      = ends_at | ended_at
```

- `locked` **не** останавливает оплату: в Tariff нет поля для этого, у агента `PauseTimerOnLock=false`
  (`SessionManager.cs:116`).
- `GET /sessions/current` отдаёт точный `secondsLeft`: агент по нему пересинхронизирует таймер
  (`SessionManager.cs:770-858`).

### 5.5 Pause / resume

- **pause** (`active` или `locked` → `paused`): `used_before += ceil(now − running_since)`, `running_since=NULL`,
  `paused_at=now`, `ends_at=NULL`. Секунда, в которую попала пауза, считается: при floor пауза/resume чаще раза в
  секунду не оплачивались бы. `locked` приходит из очереди событий агента и оплаты не касается (D-12): игрок мог уже
  разблокировать ПК. Ошибки: `409 alreadyPaused`, `409 sessionNotActive`.
- **resume** (`paused` → `active`):
  - для предоплаты нужно `left > 0`, иначе `409 sessionNotActive`;
  - для постоплаты следующая секунда должна быть по средствам: `quote_frozen(ceil((used_before + 1)/60)) ≤
    main_balance + PostpaidCreditLimit`, иначе `402` (тик остановил бы сеанс сразу);
  - `running_since=now`, `ends_at` пересчитывается;
  - ошибки: `409 notPaused`, `402`.
- pause, resume и extend принимают сеанс только своего ПК: сеанс того же игрока на другом ПК → `403 pcMismatch`
  (как `/end` и `/sessions/current`).
- Каждый переход обновляет `last_transition_at` и пушит `sessionUpdated`.

### 5.6 Продление (`/sessions/{id}/extend`, `adminExtend`)

- Только предоплата, иначе `409 postpaidSession`. Допустимые состояния: `active`, `paused`, `locked`, `ending`,
  иначе `409 sessionNotActive`.
- Проверки из §5.2, цена `quote(now)`, списание.
- Если `used(now) > purchased_sec` (грация или перерасход офлайн), сначала `used_before = purchased_sec`,
  `running_since = now`: грация бесплатна (§5.10) и не вычитается из купленного продления.
- `purchased_sec += minutes×60`; `tariff_id` меняется на тариф продления; `warnings_sent='{}'`; `ending` → `active`;
  `ends_at` пересчитывается.
- Push `sessionUpdated` и `walletUpdated`, аудит `sessionExtend` (касса). Продление кассой дополнительно ставит
  команду `extendSession {sessionId, minutes, charge:false}` (§6.4): агент перечитывает сеанс, а не списывает
  повторно (`CommandReceiver.cs:388-394`).

### 5.7 Завершение (агент `/end`, касса `/admin/sessions/end`, тик, позднее событие `ended`)

1. Сеанс берётся `SELECT … FOR UPDATE`. Если он уже `ended` → `409 sessionNotActive` с `details.session`: агент
   считает это успехом (`ServerClient.cs:307-319`). Для сеансов, известных серверу, `403`/`404` не отдаются
   (§B.25 скаута).
2. `t_end` = серверное `now` для живых вызовов и `at` события для `ended`. Присланные агентом `secondsUsed`/`endedAt`
   записываются в `agent_reported` только для аудита (`frag/paths-auth-sessions.yaml:1104-1107`).
3. Для предоплаты `used = min(used(t_end), purchased)`.
4. **Возврат** — только при предоплате и причине ∈ {`admin`, `error`}, и только за почасовые покупки. Неиспользованы
   последние купленные секунды: покупки сеанса (создание, продления; бесплатные — из событий `freeTime`, D-131)
   перебираются от новых к старым, каждая покрывает
   минуты своей `meta.quote`; пакетная часть не возвращается, почасовая — пропорционально тому, что взяла эта
   покупка. Итог — вниз до 100 тиёнов, не больше `charged_total − refunded_total`. Для одной покупки это
   `floor_to_100(paid × (purchased − used) / purchased)`. Возврат пропорционален **фактически оплаченному**, поэтому
   утечки нет. У мока при happy hour: оплачено 840 000, вернули 1 200 000 (`mock/routes/session.ts:81-83`).
   Возвратность по текущему `tariff_id` не годится: продление его перезаписывает.
5. **Постоплата:** `charge = quote_frozen(ceil(used/60)) − charged_total` (у переоткрытого сеанса, §5.12, часть уже
   списана), `overdraft` допускается.
6. `state=ended`, заполняются `ended_at` и `end_reason`.
7. После commit: `sessionUpdated`, `walletUpdated`, аудит `sessionEnd` с `meta.sessionMinutes` (флаги earlyEnd).
   Если завершение начал сервер (касса, тик), в очередь ставится команда `endSession {sessionId, reason}` (§6.4):
   агент завершает локально, его `/end` получает `409 sessionNotActive` с `details.session` и считает это успехом.
   `sessionUpdated` для такого сеанса **не** шлётся: push дошёл бы до агента раньше команды, и тот закрыл бы сеанс
   с причиной `admin` («завершена администратором») вместо `timeUp`.
8. **Пересаженный сеанс** (касса, часть 3, D-61): `/end` со старого ПК (сеанс касса пересадила с него — есть событие
   `staff`/`moved` с `data.fromPcId` этого ПК) получает `409 sessionNotActive` с «видом завершения» в `details.session`
   (тот же id, `pcId` — старый ПК, `state ended`, `endedAt` — момент пересадки, `cost 0`): агент 1.0.16 завершает локально
   чисто (`ServerClient.cs:314-319`), ничего не рассчитывается. Сеанс, не пересаженный с этого ПК, — по-прежнему
   `403 pcMismatch`. Завершение кассой перепроверяет ПК под блокировкой строки сеанса: сеанс, пересаженный между чтением и
   блокировкой, — `409 conflict sessionMoved` (касса обновляет карту и повторяет). Строка `charge` постоплаты при
   завершении несёт `pc_id` нового ПК: выручка по ПК и зоне уходит новому ПК.

Ответ: `SessionEndResult {session, charged, refunded}`.

### 5.8 Бонусы (D-106; до него — D-9)

- Бонусы порогов пополнения, акции x2, промокодов и автоматизации зачисляются на **бонусный счёт**
  (`wallets.bonus_balance`, строка `type=bonus`, `account=bonus`, M0030). До M0030 (D-9) они шли на основной баланс;
  эти деньги там и остались.
- Бонусный счёт платит только за игровое время и раньше денег (`charge` — сначала бонусы); возврат неиспользованного
  времени сначала возвращает бонусы, взятые этим сеансом. Бар, выдачи, долги его не касаются; в минус он не уходит,
  наличными не выдаётся.
- `Balance.bonus` — бонусный счёт.
- В отчётах бонусы идут отдельной строкой `bonuses` (начислено) и `bonusSpent` (оплачено ими время) и не считаются
  деньгами кассы.

### 5.9 Конфиг агента, от которого зависит биллинг и 501

`AgentServerConfig` строит `AgentConfigBuilder`. `version` = `clubs.config_version` = `HeartbeatResponse.configVersion`.

Что отправляется:

- `session.graceSec` = `Sessions:GraceSec`, `session.heartbeatSec` = `Agents:HeartbeatSec`;
  `offline.maxOfflineMinutes` = `Sessions:MaxOfflineMinutes` (240).
- `shell.features`: `shop`, `chat`, `booking`, `tournaments`, `topup`, `apps` = **false** явно; `profile` = true.
  Старые агенты считают отсутствующий флаг равным true. `gpuPanel` — выбор владельца, **по умолчанию включён** с D-127 («Игроки могут открывать
  панель видеокарты»; M0037 один раз превратил сохранённый `false` в `true`);
  `callAdmin` (касса, часть 3, D-62) — выбор владельца, **по умолчанию включён**: маршрут `/support/call-admin` и окно
  вызовов в кассе есть. M0009 один раз превратил сохранённый `false` в `true` (тот `false` ни на что не влиял — сервер
  всё равно слал `false` — и обычно был значением по умолчанию, которое консоль сохранила вместе со всем `features`).
- `games.gpuPanel.otherVendorsForPlayers` (D-127, вне контракта) = `limits.gpuPanelOtherVendors` («Игроки могут открывать
  панели AMD и Intel», по умолчанию выключен).
- `games.accountPool.enabled=false`, `games.cloudSave.enabled=false`, `updates.enabled=false`,
  `anticheat.reportViolations=true` (операция реализована, §11 S3).
- `theme` ∈ {`default`, `neon`}, `themes: []`.
- `shell.club` = {name, accent, logoUrl, wallpaperUrl, живые баннеры, rules}.

Выбор фич владельца хранится и возвращается в `GET /admin/club` (OQ-10), но агенту уходит `false` — кроме `gpuPanel` и
`callAdmin`.

Когда растут версии:

- `config_version` — PATCH `features`/`branding`/`catalog`/`rulesText`/`banners`, смена набора живых баннеров
  (§8), а также `PATCH /admin/pcs/{pcId}` с изменением `name`/`zone`/`number` (они входят в
  `AgentServerConfig.pcName/zone/number`). Кроме того, `+1` при каждом старте сервера (кроме первого): конфиг несёт
  `Agents:*`/`Sessions:*` из appsettings, а они меняются только рестартом. Цена — один `GET /config` на ПК за рестарт.
- `catalog_version` — изменение каталога игр (seed, `catalog.order/hidden`, `PATCH /admin/games/{id}`) и смена зоны ПК
  (каталог и тарифы фильтруются по зоне).
- `policy_version` — перезагрузка seed-политики.
- После bump подключённым ПК клуба ставится `refreshConfig` с **явными** флагами (`config`/`games`/`tariffs`) или
  `reloadPolicy` (§6.4) — без этого агент увидит изменение только со следующим heartbeat (≤30 с). Пустой
  `refreshConfig` не шлётся: он перечитал бы и `apps`/`products`, которые отвечают 501.

### 5.10 Время вышло (тик), постоплата без средств, офлайн

`SessionTickWorker`, раз в 1 с:

```
SELECT … FROM sessions JOIN pcs
WHERE state <> 'ended'
  AND ((pc «устоялся» AND state IN ('active','locked','ending') AND (NOT is_prepaid OR ends_at <= now()))
       OR greatest(last_heartbeat_at, last_transition_at) <= now() − MaxOfflineMinutes)
```

Это чтение — без блокировок и без лимита (D-132). Каждый сеанс, с которым есть что делать, затем обрабатывается своей
транзакцией: перечитывается тем же условием по `id` с `FOR UPDATE OF sessions SKIP LOCKED`, рассчитывается, commit, push.
Сбой или ожидание блокировки на одном сеансе — запись в лог, остальные идут дальше, этот — в следующем тике. Ночной
запрет (D-108) — так же.


- В `ends_at`: `state=ending`, push.
- В `ends_at + GraceSec`: завершение с `timeUp`. Грация бесплатна: `used` ограничен купленным.
- Тик решает только за ПК, который «устоялся»: свежий heartbeat (моложе `OfflineAfterSec`) с пустой очередью
  агента (`offlineQueue = 0`). ПК, вернувшийся из офлайна, сначала отправляет накопленные события (паузы, продления,
  своё завершение); расчёт до них выставил бы офлайн-отрезок неверно (постоплату — до «сейчас», предоплату — без
  продления). Одного WS-подключения мало.
- Для ПК офлайн сервер ждёт событий от агента: пока агент офлайн, авторитет он. После `MaxOfflineMinutes` тишины
  (и без WS) сеанс завершается принудительно с `timeUp` на момент последнего признака жизни, с отметкой
  `session_events (source='server', type='offlineTimeout', data.running)`. Если агент потом приходит со своим
  `ended@t` позже этого момента, сеанс переоткрывается (§5.12) и офлайн-игра оплачивается.
- **Постоплата (D-10):** сеанс завершается `timeUp` на границе минуты, когда следующая секунда начала бы минуту
  сверх средств: `quote_frozen(ceil((used + 1)/60)) > main_balance + PostpaidCreditLimit`. Опоздавший тик всё равно
  закрывает на `floor(used/60)` минутах (`ended_at` назад на остаток): списываются только сыгранные целиком минуты, и
  лимит соблюдается. Мок так не делает (`mock/routes/session.ts:85-90`).
- Каждые `ResyncSec` активным ПК уходит `sessionUpdated`.
- Предупреждения `warning` шлёт сам агент. Сервер только пишет их в `warnings_sent` и запускает автоматизацию
  `minutesLeft`.

### 5.11 Офлайн-реплей создания (`POST /sessions` с `startedAt` + `clientSessionId`)

- **Аутентификация:** достаточно токена агента (решение D-11, `frag/paths-auth-sessions.yaml:825-831`).
  `pcId` = `sub`; пользователь существует, не забанен и не blacklisted.
- `startedAt` старше `MaxReplayHours` (72 ч; дольше офлайн-бюджета агента `MaxOfflineMinutes`, чтобы вечер без интернета не стал бесплатным) → `400 tooOld`. `startedAt` ограничивается сверху значением `now`.
- Цена — `quote(startedAt)`. Списание идёт с `overdraft`, без `402`: иначе агент завершит сеанс `error`, и игра
  потеряется (`SessionManager.cs:717-721`). По той же причине из правил §5.2 проверяется только игрок (есть, не
  забанен, не blacklisted): тариф берётся и удалённый, `pcMaintenance`, `tariffZone`, `minorCurfew`, `tariffTime` и
  диапазон минут постоплаты не применяются.
- `409 sessionAlreadyActive` агент откладывает, а не завершает сеанс: обычно это прошлый сеанс этого ПК, чей
  `ended` ещё в очереди (после рестарта реплей идёт раньше flush); цикл обслуживания сначала отправит очередь.
- `id = clientSessionId`, если свободен. Если такой id уже есть на этом ПК, возвращается существующий сеанс.
  `running_since = startedAt`, `origin='offline'`.
- Идемпотентность: при реплее тело отличается от исходного, но возвращается сохранённый ответ
  (`frag/paths-auth-sessions.yaml:781-782`).

### 5.12 Поздние события (`POST /sessions/{id}/events`, ≤100 событий, ключ идемпотентности обязателен)

Порядок обработки:

1. Существует ли сеанс (по `id` или `client_session_id`)? Если нет → `404`, откат, ключ **не** сохраняется: агент
   повторит после реплея создания.
2. Идемпотентность.
3. События обрабатываются в порядке `at`; `at` ограничивается диапазоном [`last_transition_at`, `now`].
   Дедупликация — `UNIQUE(session_id, type, at)`.

| Событие | Действие |
|---|---|
| `locked` / `unlocked` | `state` ⇄ `locked`, на оплату не влияет |
| `warning {minutesLeft}` | добавить в `warnings_sent` |
| `paused@t` / `resumed@t` | как §5.5 в момент `t` (офлайн-пауза не оплачивается) |
| `extended@t {minutes, cost}` | предоплата, сеанс открыт, `minutes` 1..1440 (как онлайн; пакет — `package_minutes`) → `quote(t)`, `overdraft`, продление как §5.6. `data.cost` агента → `meta` (агент считал по базе, `SessionManager.cs:380-388`). Онлайн-продление тех же минут, списанное в пределах ±2 мин от `t`, второй раз не списывается: агент, потеряв ответ, применяет продление локально и ставит его в очередь (сверка по времени; надёжнее — `Idempotency-Key` агента в `data`, правка контракта) |
| `ended@t {reason}` | §5.7 с `t_end=t`. **Обязательно** по контракту (`frag/paths-auth-sessions.yaml:1287-1288`), мок не делает |
| `charged`, `started` | только записать |
| любое для `ended`-сеанса | только записать |

Событие старше `last_transition_at` записывается с `applied=false`, кроме `ended`: оно закрывает сеанс в
`last_transition_at` (часы агента отстают, а сеанс, оставленный открытым, агент подхватил бы как «зомби»).
Сеанс, закрытый тиком после `MaxOfflineMinutes` тишины (отметка `offlineTimeout`), переоткрывается в `ended_at`,
если пачка несёт `ended@t` позже него: часы снова идут (или стоят на паузе, как было), события пачки применяются,
`ended@t` рассчитывает заново (§5.7). Ответ: `204`.

**Пересаженный сеанс** (касса, часть 3, D-61): поиск по `id` или по `client_session_id` — на этом ПК или на ПК, с которого
сеанс пересадили. События старого ПК только записываются (`source='agent'`, `applied=false`, повтор пропускается) и
получают `204` под ключом идемпотентности: `403` навсегда заклинил бы очередь агента (`OfflineSessionStore.cs:659-664`), а
тик перестал бы судить этот ПК (непустой `offlineQueue`). Старое `ended` не закрывает сеанс на новом ПК. ПК, с которого
сеанс не пересаживали, — по-прежнему `403 pcMismatch`. `/pause`, `/resume`, `/extend` старого ПК не меняются: пересадка
удалила токен игрока там, и они получают `401 userToken`.

### 5.13 Разрешённые несоответствия (сводка)

| # | Мок/контракт | Сервер v1 |
|---|---|---|
| 1 | Правила цены только в кассе; киоск берёт базу | Одна функция `quote` (§5.1) |
| 2 | Возврат по базовой цене | Пропорционально оплаченному (§5.7) |
| 3 | Продление пакетом стоит `packagePrice` за любые минуты; зона и окно не проверяются | `package_minutes` принудительно, полный §5.2 |
| 4 | Бонусы в трёх разных местах | Бонусный счёт, `type=bonus` (§5.8, D-106) |
| 5 | Две модели лояльности (очки на киоске, траты в кассе) | Одна: настроенные уровни по `lifetime_spent`; `User.loyaltyLevel` = уровень − 1; `points = lifetime_spent/100`; perks генерируются из `discountPct` |
| 6 | Z-отчёт по времени и регулярке | `shift_id` и `method` в леджере |
| 7 | События `paused`/`resumed`/`extended`/`ended` не применяются | §5.12 |
| 8 | Реплей требует user-токен, отвечает 402 | §5.11 |
| 9 | Завершение ровно в 0, в том числе у офлайн-ПК | `ending` + grace, только онлайн (§5.10) |
| 10 | Смесь UTC и локального времени | `clubs.time_zone` везде |
| 11 | Идемпотентность не атомарна и не разделена по арендатору | §7.1 |
| 12 | Hard delete тарифа | Soft delete + `price_per_hour_snapshot` в сеансе |
| 13 | Промокод без лимита на клиента; PATCH затирает счётчики | `promo_redemptions` PK; серверные счётчики |
| 14 | Дедупликация автоматизации в памяти | `rule_firings` |
| 15 | `adminTopUp` без `transaction` | `{balance, transaction, bonus?}` |
| 16 | `cost` завершённого сеанса без учёта возврата | `charged_total − refunded_total` |
| 17 | Постоплата без лимита | D-10 |
| 18 | Статус ПК хранится | Выводится (§6.6) |
| 19 | `SessionState.cs:23` «пауза при блокировке» | Блокировка не останавливает оплату |
| 20 | `/sessions/current` не проверяет `pcId` | `403 pcMismatch` |

---

## 6. WebSocket hub (`/ws/agent`)

Порт `srv@1c68cc8:src/Club.Server/Realtime/AgentSocketHub.cs` с доработками по AsyncAPI §1–§10
(`cc/asyncapi/asyncapi.yaml:15-163, 335-395`).

### 6.1 Рукопожатие

- Путь `wss://host/ws/agent` (вне `/api/v1`). Подписи нет.
- Токен берётся из `Authorization: Bearer`; `?token=` принимается от старых агентов. Если присланы оба и они
  различаются → `4401`.
- Плохой токен отклоняется **до** upgrade: HTTP `401`/`403`. Агент тогда делает refresh с экспоненциальной
  задержкой (`RealtimeClient.cs:118-120`).
- Субпротокол `clubshell.v1` обязателен: сервер его выбирает. Если предложены только чужие → upgrade и close `4426`
  (`srv@1c68cc8 :71`).
- `426` и `503` на рукопожатии в v1 не используются (OQ L27).

### 6.2 Реестр соединений

- `ConcurrentDictionary<Guid pcId, Connection>`: одно соединение на ПК. Новое соединение вытесняет старое, старое
  закрывается `1000`.
- Подключение — это «онлайн» (§6.6).
- При подключении доставляются все неподтверждённые и не просроченные команды, от старых к новым. Команда,
  поставленная в очередь, пока этот бэклог уходит, отправляется после него (иначе `unlock` обгонит свой `lock`).
- Close-коды:

  | Код | Когда |
  |---|---|
  | `4401` | Токен отозван, ПК удалён, наступил `exp` токена (таймер на соединение, `srv@1c68cc8 :187`) |
  | `4426` | Не предложен `clubshell.v1` |
  | `1000` | Соединение вытеснено новым |
  | `1001` | Остановка сервера |
  | `1009` | Кадр больше 1 MiB |
  | `1008` | Нет `pong` на ping сервера за `PongTimeoutSec` |

### 6.3 Кадры и keepalive

- `WsFrame {type, id, ts, name?, payload (ключ всегда есть), ack?, supersedes?, expiresAt?}`
  (`cs/src/ClubShell.Contracts/Commands/ServerCommand.cs:656`), только text-кадры ≤1 MiB.
- Сервер шлёт кадр `ping` каждые 20 с и ждёт `pong` с тем же `id` 10 с. Нет ответа → соединение разрывается.
  Новый ping не отправляется, пока предыдущий не отвечен.
- На `ping` агента сервер отвечает `pong`.
- Непрошеные управляющие Pong агента (каждые 30 с) допускаются. `KeepAliveInterval` 30 с оставляем.
- Неизвестные `type` игнорируются.
- Кадры `event` от агента — все 7 required receive-операций AsyncAPI: `anticheatViolation` (→ `anticheat_reports`),
  `hardwareChanged` (→ `pcs.hardware` + `telemetry_events`), `offlineQueueFlushed`, а также `sessionStarted`,
  `sessionEnded`, `gameLaunched`, `gameExited` (`x-agent-emits: false` — текущий агент их не шлёт) пишутся в
  `telemetry_events`. Биллинг и статус от них не зависят: источник истины — REST (`/sessions/*`,
  `/games/{id}/launch-report`) (OQ L48). Ответа на `event` нет.
- Входящие `ack` — §6.4; входящий `pong` закрывает ожидание ping; входящий `push`/`command` игнорируется.

### 6.4 Команды: очередь, доставка, ack

1. **Постановка** (`CommandDispatcher.EnqueueAsync`):
   - `INSERT agent_commands` с обязательным `expires_at` (`Agents:CommandTtlMin`) у всех команд, которые шлёт
     v1 (OQ L113: обязательно для power/update/launchGame);
   - если указан `supersedes` и прежняя команда ещё не доставлена → ей ставится `superseded_at`;
   - если ПК подключён, команда отправляется сразу и получает `delivered_at=now`.
2. **REST-fallback:** `HeartbeatResponse.pendingCommands` = число неподтверждённых, не просроченных и не вытесненных
   команд, **кроме** доставленных по текущему живому WS за последние 5 мин (N1: иначе REST-drain ждёт команду,
   уже выполняемую по WS, до 5 мин). Затем агент вызывает `GET /agents/{pcId}/commands` (от старых к новым) и
   `POST …/ack`.
3. **Ack по WS или REST:**
   - `acked_at` и `ack` перезаписываются при каждом повторе, это допустимо;
   - `message` получает второй REST-ack с `ackedAt`;
   - неизвестная или чужая команда → `404 what=command`;
   - ack завершает `TaskCompletionSource` в `CommandDispatcher`, на котором ждёт `adminCommand`.
4. **`adminCommand`:** постановка в очередь и ожидание ack до `AckWaitSec`. ПК офлайн →
   `{ack:{ok:false, error:{code:agentOffline}}}`, команда остаётся в очереди. Таймаут → `code timeout`. Касса обязана
   читать `ack.result` вместе с `ack.ok`.
5. **Имена** — все 19 команд AsyncAPI; отправляются только те, что `x-server-status: required`. У каждой
   required-команды есть типизированный построитель payload (DTO из Contracts) и тест формы кадра.

   | Команда | AsyncAPI | Кто ставит в v1 | Payload / что проверить в `ack.result` |
   |---|---|---|---|
   | `lock` | required | касса, автоматизация `lockPc` | `LockCommand{reason:staff, message?}` |
   | `unlock` | required | касса | без payload |
   | `message` | required | касса (`from:"Администратор"`, `requiresAck:true`), автоматизация (от имени клуба, `requiresAck:false`) | `MessageDeliveryResult`; второй REST-ack с `ackedAt` |
   | `reboot`, `shutdown` | required | касса (`delaySec:5, force:false`), автоматизация `shutdownPc` (`delaySec:30`) | `PowerCommand`; `ScheduledResult` |
   | `endSession` | required | сервер при завершении кассой или тиком (§5.7) | `EndSessionCommand{sessionId, reason}`; `SessionResult` |
   | `extendSession` | required | сервер при `adminExtend` (§5.6), всегда `charge:false` | `ExtendSessionCommand`; `SessionResult` |
   | `reloadPolicy` | required | сервер при росте `policy_version` (§5.9) | без payload; `{version}` |
   | `setPolicy` | required | триггера в v1 нет (редактора политики в контракте нет); построитель и тест есть | `Policy`; `{version, applied}` |
   | `refreshConfig` | required | сервер при росте `config_version`/`catalog_version`, тарифы (§5.9) | `RefreshConfigCommand` с явными флагами; `{refreshed[]}` |
   | `wake`, `launchGame`, `killGame`, `screenshot`, `remoteControlStart`, `remoteControlStop`, `update`, `showAds`, `setVolume` | notImplemented | не отправляются | — |

   `expires_at` (`Agents:CommandTtlMin`) ставится у всех отправляемых команд. Зависимые команды (`lock` →
   `unlock`) ставятся через `supersedes`, как требует AsyncAPI §7.

### 6.5 Pushes (не чаще одного раза, без очереди)

| Push | Кому | Когда |
|---|---|---|
| `sessionUpdated` (`Session`) | ПК сеанса | любой переход, resync 30 с; касса, часть 3: после пересадки — сеанс новому ПК, затем старому ПК его «вид завершения» (`pcId` старого ПК, `state ended`, `cost 0`, D-61) |
| `walletUpdated` (`Balance`) | все ПК с валидным токеном пользователя | после commit денег (и продажи бара с баланса, и её аннулирования) |
| `userRevoked {userId, reason}` | ПК пользователя | бан/blacklist, сброс пароля кассиром (OQ-24); касса, часть 2: `sessionEnded` — завершение кассой (любая роль) и конец времени временного гостя, после команды `endSession`; `seatTaken` — касса посадила на этот ПК другого, до push сеанса (§3.4), и пересадила сюда сеанс (другой игрок нового ПК); касса, часть 3: `seatMoved` — сеанс игрока пересажен с этого ПК, после «вида завершения»; не `logout` |

Это все три push с `x-server-status: required`. `notification`, `pcStatusChanged`, `chatMessage`, `orderUpdated`,
`bookingUpdated`, `tournamentUpdated` в AsyncAPI — `notImplemented`: сервер v1 их **не** шлёт (мок шлёт
`pcStatusChanged`, агент его всё равно игнорирует; сообщения автоматизации идут командой `message`).

### 6.6 Статус ПК (выводится)

```
maintenance                                        → maintenance
!(hub.IsConnected(pc) || now − last_heartbeat_at < OfflineAfterSec)  → offline
open session state=locked                          → locked
open session                                       → busy
иначе                                              → free
```

`PcStatusWorker` раз в 5 с сравнивает выведенные статусы с прошлым снимком в памяти. При переходе в `offline` он
пишет `telemetry_events kind='pcOffline'` (счёт обрывов для здоровья, §4.2) и ставит вебхук `pcOffline`. Плановая
остановка не считается (SHELL_CHANGES 44): ни события, ни вебхука, если за `Agents:PlannedOfflineMin` (15 мин) до этого
ПК получил команду `reboot`/`shutdown` или агент сам закрыл сокет (`pcs.goodbye_at`). Агент закрывает сокет сам, когда
останавливается: Windows выключается или перезагружается (из кассы, по расписанию, сервером бездиска), служба
остановлена или обновляется. При пропаже питания, сбое или обрыве сети он этого сделать не может. Ответ агента на
закрытие со стороны сервера отметкой не считается, новое подключение её снимает. Плановая перезагрузка — команда
`reboot` или goodbye с причиной `reboot` (агент сам начал перезагрузку, `pcs.goodbye_reason`) — ждёт возвращения ПК: если
он так и не вышел из `offline` за `PlannedOfflineMin` после ухода (не загрузился, синий экран, PXE), пишется `pcOffline`
с `afterPlannedReboot: true` и вебхук (SHELL_CHANGES 60). Выключение и goodbye без причины (Windows выключил кто-то
другой, служба остановлена) инцидентом не становятся. При переходе в `free` запускает таймер
автоматизации `pcIdleMinutes`. Push `pcStatusChanged` не шлётся (§6.5). Мок
статус offline не ставит никогда (`mock/db.ts:839`).

### 6.7 4401 по истечении токена

При приёме соединения запоминается `exp` токена, и ставится таймер на закрытие `4401` в момент `exp`. Агент сам
обновляет токен за 2 мин до `exp` и переподключается (`ServerConnection.cs:282-311`). Отзыв (`cv`++, удаление ПК)
закрывает соединение немедленно. Отзыв, закоммиченный между проверкой токена и регистрацией сокета, соединения ещё не
видит, поэтому после регистрации `cv` и `deleted_at` читаются повторно. Кадры, пришедшие после `4401`, не
обрабатываются.

### 6.8 Масштабирование

v1 — **один инстанс**: реестр соединений и ожидание ack живут в памяти. Команды при этом лежат в БД, поэтому
рестарт ничего не теряет: они доставляются при переподключении или через REST.

Для нескольких инстансов потребуется:

- маршрутизация команд и push через `LISTEN/NOTIFY` (канал `pc_<id>`) к инстансу, держащему сокет;
- sticky-сессии для WS.

Воркеры уже безопасны: advisory lock и `SKIP LOCKED`. Защита от случайного второго инстанса (`Realtime/HubLock.cs`,
берётся вместе с воркерами при `Workers:Enabled`, так что тестовые хосты его не берут): при старте, **до** миграций и
seed (ключ регистрации, политика), берётся `pg_try_advisory_lock('CSHub')` на отдельном соединении на всё время жизни
процесса. Если он занят — лог `Critical` и выход, общая БД не тронута.

---

## 7. Идемпотентность, конверт ошибок, время

### 7.1 Idempotency-Key

- **Где:**
  - агент шлёт ключ всегда на `POST /sessions`, `/sessions/{id}/extend`, `/sessions/{id}/events`;
  - касса шлёт на 7 денежных маршрутах (`apps/admin/src/api.ts:142-157`);
  - остальные маршруты из `IdempotencyKeyOptional` тоже поддерживаются.
- **Таблица:** PK (`principal`, `method`, `path` без query, `key`).
  - `principal` = `pc:<pcId>` для агента, `club:<clubId>` для персонала — без этого можно воспроизвести чужой ответ
    (у мока ключ только METHOD+URL, `mock/db.ts:492`);
  - версия UUID не проверяется: ключ событий детерминирован (`OfflineSessionStore.cs:906-912`).
- **Поток** — внутри бизнес-транзакции:

```
INSERT INTO idempotency_keys(...) VALUES (...) ON CONFLICT DO NOTHING;   -- конкурентный близнец ждёт на индексе до commit
0 строк  → SELECT status_code, response → ответ + Idempotent-Replayed: true
1 строка → обработчик в той же транзакции → UPDATE status_code, response → COMMIT
ошибка/4xx → ROLLBACK → ключа нет (ошибки не хранятся; повтор исполняется заново; покрывает 404 ранних событий)
```

- `request_hash` сохраняется. Несовпадение только логируется: реплей `POST /sessions` законно приходит с
  дополненным телом. **Исключение** (касса, часть 3, D-70): новые маршруты кассы — продажа бара и её аннулирование,
  пересадка, массовая команда — вызывают `ExecuteHttpAsync(strictBody: true)`: известный ключ с другим телом —
  `409 conflict reason=idempotencyKeyReused`, ничего не воспроизводится. Касса переиспользует висящий ключ для того же пути
  и тела 2 минуты (`api.ts:207-216`); `saleId` в теле не даёт двум корзинам получить один ключ.
- Длинные транзакции ограничены `SET LOCAL lock_timeout = '10s'` — это меньше 15-секундного тайм-аута агента.
- Чистка: `MaintenanceWorker` раз в 10 мин удаляет строки старше `TtlHours`.

### 7.2 Конверт ошибок и отображение кодов

Тело всегда `{"error":{"code","message","details" (ключ присутствует, null если пусто),"traceId"}}`. `ApiException`
бросается из любого слоя, `ApiErrorMiddleware` его сериализует. Необработанное исключение → лог с trace-id и
`500 internal`.

| ErrorCode | HTTP | Типичные `details` |
|---|---|---|
| `validation` | 400 | `field`, `reason` (`required\|min\|max\|enum\|format\|taken\|tooOld\|unsupported\|digits4to8\|self`) |
| `unauthorized` | 401 | `reason` (`expired\|invalid\|revoked\|reused\|clockSkew\|signature\|clubKey\|userToken\|badCredentials\|invalidPin`), `problem` |
| `insufficientFunds` | 402 | `required`, `available` (Money; в admin — как в схеме) |
| `forbidden` | 403 | `reason` (`pcMismatch\|notOwner\|pendingApproval\|clubDisabled\|banned\|guest\|guestDisabled\|ownerOnly\|zoneNotAllowed\|ageRestricted`) |
| `policyDenied` | 403 | `rule` |
| `notFound` | 404 | `what` / `route` |
| `conflict` | 409 | `reason` (`activeSessionElsewhere\|shiftOpen\|noShift\|pcBusy\|postpaidSession\|alreadyPaused\|notPaused\|replay\|superseded`) |
| `sessionNotActive` / `sessionAlreadyActive` | 409 | `session` / `{sessionId, pcId}` |
| `rateLimited` | 429 | `retryAfterSec` + заголовок `Retry-After` |
| `internal` | 500 | — |
| `notImplemented` | 501 | `{reason:"notImplemented"}` |
| `serverUnavailable` | 503 | только при недоступной БД (`Retry-After: 5`) |
| `versionMismatch` | 426 | не используется в v1 |

Коды, которые формирует только агент, сервер не отдаёт: `gameNotInstalled`, `gameLaunchFailed`,
`accountPoolExhausted`, `antiCheatBlocked`, `agentOffline` (последний бывает только внутри `ack`), `timeout`,
`protocolError`. Неизвестный маршрут `/api/v1/*` → `404 notFound details.route`. Некорректный JSON →
`400 validation`. Не-JSON `Content-Type` у реализованной операции — тоже `400 validation`: эндпоинты принимают любой
тип (`AcceptsMetadata */*`), иначе маршрутизация отбросила бы их и ответил бы fallback `404`. Ошибки тела целиком —
`field=body` с `reason` из контракта (как в моке): `json` — не JSON, `parse` — `Content-Type` или размер, `schema` —
тела нет или это не объект.

### 7.3 Трассировка и время

- `X-Trace-Id`: валидный GUID из запроса возвращается **как есть**, в виде сырой строки. club-server его
  переформатирует (`srv/ApiErrors.cs:55`) — здесь так не делаем. Если заголовка нет, генерируется новый. Тот же id
  попадает в `error.traceId` и в scope логов.
- `X-Server-Time` (`.fffZ`) ставится на каждом ответе, включая 304 и 501. Поля `serverTime` в
  register/heartbeat/tariffs берутся из того же `TimeProvider`.
- **Авторитет времени — сервер.** Агент корректирует смещение по heartbeat и по `clockSkew`. Все бизнес-расчёты
  используют серверное `now`; время агента учитывается только для офлайн-событий, в пределах [`last_transition_at`,
  `now`].
- Календарная логика (окна тарифов, weekdayPct, праздники, happy hours, комендантский час, дни отчётов) считается в
  `clubs.time_zone` через `ClubTime`. На проводе всегда UTC.
- **ETag** (RFC 9110, в кавычках):
  - `policies`: `"p<policy_version>"`;
  - `config`: `"c<config_version>"`, агент `If-None-Match` не шлёт, всегда 200;
  - `games`: `"g<catalog_version>-<hash(zone, lastPlayed пользователя, «без Vanguard» — D-74)>"`;
  - `tariffs`: хеш `items`, но `/tariffs` **всегда отвечает 200** и игнорирует `If-None-Match` (OQ L87).

### 7.4 Пагинация

`Paging.Normalize`:

- `page` < 1 или не число → 1;
- `pageSize` = 0 или не число → 50;
- `pageSize` < 0 → 1;
- `pageSize` больше максимума → максимум (200; для `/games` — 1000).

Ответ `{items, total, page, pageSize}` с фактически применёнными значениями.

---

## 8. Фоновые задачи

Шаблон club-server (`srv/StorageWorker.cs:16-38`):

- `BackgroundService` держит выделенное соединение с `pg_advisory_lock(key)` на всё время жизни, так что второй
  инстанс ждёт;
- цикл: try/catch + `LogWarning` + `Task.Delay(interval, TimeProvider)`;
- у каждого воркера есть `public static Task RunOnceAsync(…)` для тестов;
- регистрация только при `Workers:Enabled`.

| Воркер | Ключ lock | Период | Что делает |
|---|---|---|---|
| `SessionTickWorker` | `CSSess` | 1 с | `ending`/`timeUp` + grace (§5.10), остановка постоплаты по средствам, принудительное завершение офлайн-сеансов после 240 мин тишины, resync push каждые 30 с |
| `PcStatusWorker` | `CSPcSt` | 5 с | Смена выведенного статуса → `telemetry_events kind=pcOffline` и вебхук `pcOffline`, автоматизация `pcIdleMinutes` (push нет, §6.5) |
| `HealthWorker` | `CSHlth` | 30 с | Часовые корзины из `pc_metrics`; issues hot/trend/fpsDrop/unstable; тикеты (один на пару ПК+вид, эскалация, без повторного открытия 6 ч), `autoMaintenance`, вебхук `hardware`. **Без симуляции** (`mock/health.ts:386-452`) |
| `ClubTickWorker` | `CSClub` | 60 с | Хеш набора живых баннеров → `config_version++` при изменении (OQ-21); автоматизация `minutesLeft` |
| `WebhookWorker` | `CSHook` | 1 с | `webhook_outbox`: клубы параллельно (D-138), POST с таймаутом 5 с, 3 повтора с задержкой; перед отправкой отклоняет адреса loopback, private, link-local и metadata (OQ-11); обновляет `last_status`/`last_at` |
| `MaintenanceWorker` | `CSMant` | 10 мин | Удаление ключей идемпотентности старше 24 ч, `pc_metrics` старше 8 д, `telemetry_events` старше 30 д, просроченных токенов (refresh, user, staff, qr); вызовы администратора: без ответа 12 ч — `resolved` («auto»), старше 30 д — удаление (касса, часть 3); неверные PIN старше окон лимитов и браузеры, которым клуб больше не доверяет (D-76); сверка кеша баланса с леджером (раз в сутки, `LogError` при расхождении) |

- **Сверка офлайн-событий** фонового воркера не требует: она синхронна в `POST /sessions/{id}/events` и
  `POST /sessions` (реплей). Хвосты закрывает `SessionTickWorker`.
- **Статусы заказов:** в v1 не нужны — заказы notImplemented. Воркер появится вместе с `createOrder`.
- Критические секции короче жизни воркера используют `pg_advisory_xact_lock`, например bootstrap клуба при первом
  старте.

---

## 9. Идентичность ПК и club-server

**Факты:**

- HWID считаются по-разному.
  - Хелпер: `sha256(lower(SMBIOS UUID)|board serial)` (`srv/Club.Helper/WindowsPlatform.cs:111`).
  - Агент: `sha256` от uuid, board, cpu, серийного номера первого диска и MAC, с fallback-GUID на VM
    (`cs/src/ClubShell.Core/Security/Hwid.cs:118-136, 186-207`).
  - HWID агента меняется при замене диска или сетевой карты.
- Номер места в club-server определяет IP (DHCP) и hostname (`KeaHostSync.cs:48-68`).
- Ключи и аудитории JWT разные: `X-Club-Key` агента ≠ ключ diskless; `club-agent` ≠ `club-diskless`.

**Решение (вариант E скаута):**

- Два независимых реестра. Слабая связь — по нормализованному MAC.
- club-server авторитетен для физического места (номер, имя). Центральный сервер авторитетен для всего
  коммерческого и для мест без ПК (консоли, VR).
- Зависимость односторонняя: центральный сервер читает club-server, club-server ничего не знает о шелле.

| | v1 | Фаза 2 (после решения владельца) |
|---|---|---|
| Хранение | `pcs.mac_address` из `AgentRegisterRequest.macAddress` (lower-case, двоеточия) | То же |
| Номер/имя | Вводятся в кассе; README: «ставьте тот же номер, что в панели diskless» | `DisklessSyncWorker` (lock `CSDisk`, 60 с) читает `Diskless:BaseUrl` (нужен стабильный read-only эндпоинт и токен в club-server). Для связанных ПК номер и имя зеркалируются, `PATCH number` → `409 conflict` |
| Одобрение | Отдельное в каждом домене доверия | Опционально: автоодобрение агента, чей MAC совпадает с одобренной машиной |
| Замена диска | Неизвестный HWID с MAC существующего ПК: с подписью его секретом или с его `MachineGuid` — тот же ПК с новым HWID (D-110); иначе новый ПК в `pendingApproval` со свободным номером и `duplicate_of` старого, владелец объединяет. Перепривязки только по MAC нет: MAC подделывается | То же |
| Зоны | Не синхронизируются (тарифные зоны ≠ сетевые) | То же |

Общий вход персонала для club-server и центрального сервера — не в v1. Дизайн токенов персонала не мешает позже
выпускать RS256 JWT `role=owner` для club-server. PIN кассира туда не принимается никогда.

---

## 10. Тестирование и приёмка

### 10.0 Инфраструктура

- `ServerFixture : WebApplicationFactory<Program>, IAsyncLifetime`:
  - создаёт `CREATE DATABASE clubshell_test_<guid>` и удаляет её через `DROP … WITH (FORCE)` до 20 попыток
    (`srv/TestDatabases.cs:13-31`);
  - отдельный временный путь для ключа JWT и pepper;
  - `Workers:Enabled=false`, `Seed:Dev=true`, `Club:AutoApprovePcs=true`;
  - словарь `Settings` для переопределений.
- Строка подключения администратора — из `CLUBSHELL_TEST_PG`, по умолчанию `Host=localhost;Username=postgres`.
  У club-server она зашита как unix-socket (`srv/ServerFixture.cs:11`).
- `FakeClock : TimeProvider` в DI — чтобы проверять тики и сроки без ожидания.
- `TestAgent`: подписывает запросы так же, как `RequestSigningHandler` (порт `srv@1c68cc8 ServerFixture.cs:60, 99`).
- Локально на машине разработки установлены .NET SDK 10.0.401 и PostgreSQL 18.6 (порт 5433, `CLUBSHELL_TEST_PG`),
  поэтому каждый срез собирается и тестируется локально до пуша. CI (job `server`, заводится в S0) повторяет это
  на ubuntu с `postgres:18`. На другой машине подойдёт любой PostgreSQL 18, например `docker compose up postgres`,
  и `CLUBSHELL_TEST_PG`.

### 10.a Соответствие контракту

- Хелпер `Contract`: весь `server/contracts/openapi.json` загружается в `SchemaRegistry`, Draft 2020-12,
  неизвестные ключевые слова разрешены, `RequireFormatValidation` (`srv/TestHelpers.cs:59-108`).
- `Contract.AssertResponse(operationId, status, body)` находит схему ответа по `operationId` и статусу. Проверяются
  и ошибки (`ServerError` + `code` + `reason`).
- Все HTTP-ответы в тестах проходят через `ContractValidatingHandler` фикстуры, поэтому **каждый** ответ
  валидируется автоматически, а не по выбору автора теста.
- Покрытие: фикстура собирает множество `operationId`, по которым пришёл валидный ответ. Тест `Coverage` для каждого
  среза проверяет, что все его операции (таблица §11) покрыты.
- Отдельные тесты:
  - «каждая notImplemented-операция → 501 с конвертом, никогда не 404»;
  - «каждый `/admin/*` 2xx имеет JSON-тело»;
  - «admin `T|null` сериализуется как null».
- Тест-векторы подписи, CORS preflight, 401-причины на каждый режим аутентификации.
- `MigrationTests`: down до 0, up, down, up (`srv/MigrationTests.cs:10-20`).
- `LedgerInvariantTests`: после каждого сценария `SUM(ledger) = wallets`.

### 10.b Реальный агентский `ServerClient`

`AgentHarness` (`server/tests/ClubShell.Server.Tests/AgentHarness.cs`) использует `ClubShell.Core` как
`ProjectReference` и собирает DI:

- WS-сценарии идут против `KestrelServerFixture` (`UseKestrel`, `127.0.0.1`, порт 0). С Kestrel `TestServer`
  недоступен, поэтому там `ServerClient` оставляет свой штатный socket-handler и ходит на `127.0.0.1`; REST-сценарий
  S1 идёт через in-process handler, как описано ниже. В обоих случаях в конвейер клиента добавлен
  `ContractValidatingHandler`;
- `ConfigureServerHttpClient(...)` (`cs/src/ClubShell.Core/Http/RetryPolicy.cs:137`); primary handler именованного
  клиента `RetryPolicy.HttpClientName` заменяется на `factory.Server.CreateHandler()`. Так реальный конвейер Polly и
  `RequestSigningHandler` работают поверх in-process сервера;
- `ITokenStore` — реализация в памяти;
- `Hwid` над фейковым `IHardwareIdSource`;
- `AgentSettings.Server.BaseUrl = http://localhost/api/v1`.

Сценарии:

| Срез | Сценарий через `ServerClient` |
|---|---|
| S1 | register → pendingApproval → одобрение → register → heartbeat → config → policies (304 на второй) → commands/ack; истечение access → реактивный refresh; `clockSkew` → коррекция и повтор; `RealtimeClient` против `factory.UseKestrel()` (есть в .NET 10): рукопожатие, ping/pong, команда `lock` → ack, вытеснение 1000, 4401 на `exp` |
| S2 | login (пароль, карта, гость) → balance → tariffs → createSession → current (`secondsLeft`) → pause/resume → extend → end; offline replay (`startedAt`, `clientSessionId`) + events batch с тем же ключом; неверный пароль считается один раз |
| S3 | games (страницы по 500, 304), getGame, launch-report (повтор → без дубля), getPc, manifest → 204 |
| S4 | касса открывает сеанс → агент видит `sessionUpdated`; команда `message` → ack и второй ack с `ackedAt` |
| D-78 | старт после истечения access → refresh без регистрации; потерянный ответ refresh → `reused` → подписанная регистрация в `enforce`, секрет тот же, и с часами ПК на 2 ч вперёд (`X-Server-Time` ответа refresh); без сохранённых токенов в `audit` регистрация как раньше; отказ без доказательства не трогает живой сокет ПК |

Для гонок используются параллельные запросы: двойной `createSession` → ровно один 201 и один 409; двойной ключ
идемпотентности → один эффект.

### 10.c Playwright-e2e кассы против реального сервера

- В `tests/shell-e2e/playwright.config.ts` добавляется переключатель `ADMIN_SERVER=real`. Вместо
  `pnpm --filter @clubshell/mock-server …` команда `webServer` становится
  `dotnet run --project server/src/ClubShell.Server --urls http://localhost:8091`, с окружением
  `ASPNETCORE_ENVIRONMENT=Development`, `ConnectionStrings__Club=<временная БД>`, `Seed__Dev=true`,
  `Cors__AllowedOrigins__0=http://localhost:1431`. Health URL тот же (`/health`).
- `admin/console.spec.ts` (379 строк) должен проходить без правок, кроме тех мест, где он проверяет поведение мока,
  признанное неправильным (возврат по базе и т.п.). Каждая такая правка перечисляется в PR.
- CI job `e2e-admin-real` на ubuntu + `postgres:18` запускается в S4 (частичный набор: map/shift) и в полном объёме
  в S5.
- Как сделано в S4: базу создаёт не конфиг, а вызывающий — `ADMIN_SERVER_DB` (строка Npgsql к пустой одноразовой БД;
  в CI её создаёт сервис `postgres:18` через `POSTGRES_DB`). В режиме `real` dev-сервер киоска не стартует (запуск
  `--project admin`), а проект `admin` в S4 получал `grep` частей «вход/карта/смена» (5 тестов). S5 снял `grep`:
  против реального сервера идёт весь `console.spec.ts`. Ключ JWT и pepper — во временном каталоге. Правок
  `console.spec.ts` в S4 не понадобилось.

- Как сделано в S5 (весь `console.spec.ts` против реального сервера: 12 тестов проходят, 2 пропускаются):
  - окружение сервера e2e: `Club__EnrollmentKey=e2e` и `Club__AutoApprovePcs=true` (спека сама регистрирует ПК с ключом `e2e`);
    `Seed__DevPcs=true` — 12 мест зала, одобренные и только что виденные (флаг только для e2e: тесты сервера работают с
    `Seed:Dev` без мест) вместе с `Agents__OfflineAfterSec=31536000`: без агентов места остаются свободными;
    `Catalog__GamesSeedPath=tests/shell-e2e/admin/games.e2e.json` (CS2 с путями настроек игрока, Rust без; VALORANT с
    Vanguard и Apex Legends с EAC — для D-74: без Vanguard скрывается только первая);
  - правки `console.spec.ts` (перечислены в PR): тест регистрации клиента шлёт полное `hardware`, MAC через двоеточия и
    подписывает `POST /auth/login` подписью агента (`signature()`; мок её не проверяет); два теста, рассчитанные на мок,
    при `ADMIN_SERVER=real` пропускаются — «PC health…» (симулятор телеметрии мока; сервер выводит заявки из телеметрии
    агентов, это `HealthTests`) и «the owner sees every club of the network…» (`GET /admin/network` → 501, D-19).

### 10.d Паритет с MockServer

- Мок остаётся dev- и e2e-сервером для киоска.
- В `server/README.md` ведётся таблица «Сознательные отличия от мока»: §5.13, пункты E1–E15 agent-скаута,
  пункты 1–15 admin-скаута.
- Ошибки мока, которые мешают агенту или кассе увидеть реальное поведение, исправляются в моке отдельными задачами:
  `offline` статус, `ended`-событие, `expiresAt` у power-команд, флаги фич в config.
- Правило: новое поведение, видимое на проводе, сначала попадает в контракт, потом в сервер, затем мок
  догоняет контракт.

---

## 11. Срезы реализации

Общие критерии выхода любого среза:

- CI-job `server` зелёный: build с `/warnaserror` и тесты;
- все ответы среза проходят валидацию схем;
- тест `Coverage` среза зелёный;
- `NotImplementedTests` зелёный: каждая ещё не реализованная операция контракта отвечает 501 с конвертом (набор
  реализованных `operationId` берётся из того же списка, что и таблица 501);
- чек-лист ревью (не автотест): `server/README.md` обновлён, отличия от мока внесены в его таблицу.

### S0 — скелет, миграции, аутентификация, health, 501 catch-all

- **Операции:** нет бизнес-операций. `/health`, 501 для всех 102 операций, fallback 404.
- **Файлы:**
  - `server/Directory.Build.props`, `server/ClubShell.Server.sln`, `server/contracts/*`,
    `server/scripts/sync-contracts.ps1`;
  - записи в `cs/Directory.Packages.props`;
  - `ClubShell.Server.csproj`, `Program.cs`, `appsettings*.json`, `Infrastructure/*`;
  - `Db/Migrations/M0001_Core.cs` (networks, clubs, pcs, agent_refresh_tokens, agent_commands, pc_metrics,
    telemetry_events, anticheat_reports, staff, staff_tokens, idempotency_keys);
  - `Auth/TokenService.cs`, `Auth/RequestSignature.cs`, `Auth/ReplayLog.cs`, `Auth/AgentAuthMiddleware.cs`
    (все режимы, кроме user и staff — у них заглушки 401);
  - bootstrap клуба;
  - `Idempotency/Idempotency.cs`;
  - `.github/workflows/server.yml` (ubuntu, `postgres:18` service, setup-dotnet из `global.json`, build/test; шаг
    contracts-drift: `server/contracts/REF` против checkout `deepunites/club-contracts@REF`).
- **Тесты:**
  - `ErrorEnvelopeTests` (trace echo, X-Server-Time, `details:null`);
  - `SigningTests` (векторы `base.yaml:115-121`, окно, `missing`/`mismatch`, повтор не отклоняется);
  - `NotImplementedTests`;
  - `MigrationTests`;
  - `IdempotencyTests` (конкурентный близнец ждёт; ошибка не сохраняется);
  - `PagingTests`.
- **Выход (тесты):** `MigrationTests` (down → up → down → up на пустой БД); `NotImplementedTests` — 102 из 102
  операций → 501 с `code=notImplemented`, ни одного 404; `GET /health` → 200 `{status:"ok"}`; `SigningTests`
  проходят векторы `base.yaml:115-121`; `IdempotencyTests` зелёные; job `server` зелёный в CI.

### S1 — агенты + WS hub

- **Операции:** `register`, `refresh`, `heartbeat`, `sendTelemetry`, `getConfig`, `getPolicies`, `getCommands`,
  `ackCommand`, `/ws/agent`.
- **Файлы:** `Agents/*`, `Realtime/*`, `Auth/TokenService` (refresh, cv), seed политики из `data/policy.json`, иначе
  `config/policies.example.json`. `Admin/Club/ClubSettings.cs` в S1 не нужен: `clubs.settings` пуст до
  `PATCH /admin/club` (S5), поэтому `shell.club` несёт только имя клуба; чтение jsonb приходит с S5. Rate limit
  register/refresh (§3.6) — не в S1.
- **Тесты:**
  - `AgentApiTests` (pendingApproval + `details.pcId`, повторная регистрация = тот же pcId, refresh reuse → 401
    reused и отзыв, hwid mismatch → revoked, удалённый ПК → 401 revoked, pcMismatch, telemetry 120/1024, callAdmin
    events → `telemetry_events`);
  - `ConfigTests` (флаги false явно, `version` = `configVersion`);
  - `PolicyETagTests`;
  - `CommandQueueTests` (expiry → не отдаётся, supersedes, двойной ack, `pendingCommands` без живых WS-команд);
  - `CommandCatalogTests` (каждая из 10 required-команд строится и валидна по схеме AsyncAPI-сообщения; 9
    notImplemented-команд `CommandDispatcher` отказывается ставить);
  - `WsEventTests` (все 7 событий принимаются и пишутся, неизвестный `type` игнорируется, соединение живо);
  - `SocketHubTests` (Kestrel: subprotocol/4426, заголовок против query → 4401, вытеснение 1000, ping/pong timeout,
    1009, redelivery при подключении, 4401 на `exp`);
  - `AgentHarness` S1 (§10b).
- **Выход (тесты):** `AgentHarness` S1 — реальный `ServerClient`/`RealtimeClient` проходят сценарий §10b S1;
  команда `lock`, поставленная при живом WS, получает ack по WS, а поставленная при отключённом WS — через
  `pendingCommands` → `GET /commands` → REST-ack; `Coverage` = 8 операций S1; `CommandCatalogTests`,
  `WsEventTests`, `SocketHubTests` зелёные.

### S2 — вход игрока, пользователи, сеансы, биллинг, кошелёк

- **Операции:** `login`, `startQrLogin`, `getQrLoginStatus`, `guestLogin`, `logout`, `getUser`, `updateUser`,
  `getUserStats`, `getUserAchievements`, `getUserLoyalty`, `getCurrentSession`, `createSession`, `pauseSession`,
  `resumeSession`, `endSession`, `extendSession`, `postSessionEvents`, `getTariffs`; сверх контракта
  `GET /wallet/{userId}/balance` и `/users/{userId}/game-settings` (GET list, DELETE).
- **Файлы:** `M0002_Players.cs`, `Auth/PlayerAuthEndpoints.cs`, `Auth/UserTokens.cs`, `Auth/Passwords.cs`,
  `Users/*`, `Sessions/**`, `Wallet/*`, `SessionTickWorker`.
- **Тесты:**
  - `PricingTests` (кейс e2e 1 008 000; half-up; пакет; weekday/holiday в зоне клуба);
  - `PurchaseRulesTests` (таблица §5.2);
  - `SessionLifecycleTests` (`secondsLeft` после pause, lock не останавливает оплату, extend пакетом);
  - `SettlementTests` (возврат пропорционально оплаченному, постоплата ceil, 409 + `details.session` на повторный
    end);
  - `OfflineReplayTests` (agent-only, `tooOld`, overdraft, `clientSessionId`, ранние события → 404 без ключа, затем
    успех);
  - `EventsTests` (paused/resumed/extended/ended в прошлом, дедупликация);
  - `TickTests` (FakeClock: ending → grace → timeUp; офлайн-ПК не трогается до 240 мин; постоплата по средствам);
  - `AuthTests` (badCredentials один раз на trace, `UNIQUE(pc_id)` вытесняет, `offlineHash` проверяется алгоритмом
    агента, нет `userRevoked` после logout);
  - `LedgerInvariantTests`;
  - `AgentHarness` S2.
- **Выход (тесты):** `AgentHarness` S2 проходит сценарий §10b S2, включая офлайн-сеанс; после каждого теста
  среза `LedgerInvariantTests` (`SUM(ledger) = wallets`) зелёный; `Coverage` = 18 операций S2 + `getBalance`.
- **Как сделано (отклонения от плана, с причинами):**
  - Файлов меньше, чем в §2.2: `Sessions/SessionService.cs` держит строку сеанса и её часы, правила §5.2, расчёт §5.7
    и применение событий §5.12; `Sessions/Billing/Pricing.cs` — цену и настройки клуба; `Users/UserEndpoints.cs` —
    профиль, статистику, лояльность и заглушки game-settings; `Wallet/WalletEndpoints.cs` — тарифы и баланс. Отдельные
    `SessionRepository`, `PurchaseRules`, `Settlement`, `UserRepository`, `Loyalty` с одним вызывающим не нужны.
  - Промо- и скидочных таблиц в M0002 нет: скидки (группы, happy hours, уровни) живут в `clubs.settings` (§4.2),
    `promo_codes` — M0005. Пока ключа в `settings` нет, правила нет (100 %, без скидок, комендантский час 22:00–06:00
    для младше 18). `Seed:Dev` кладёт туда группы мока (staff −50 %, student −15 %, …).
  - В `Seed:Dev` тариф Standard без зон (у мока — `Standard`, `Bootcamp`): ПК, зарегистрированный агентом, приходит без
    зоны (`pcs.zone = ''`), и правило `tariffZone` закрыло бы ему Standard. Демо-балансы — строки `adjustment`.
  - Постоплата на пакетном тарифе считается почасово по `price_per_hour_snapshot`: в сеансе заморожена только почасовая
    цена, а «пакет за любые минуты» для открытого сеанса не определён.
  - Постоплата останавливается на границе минуты, когда следующая секунда не по средствам (§5.10); тот же порог даёт
    `402` на создание (первая минута) и `resume` постоплаты — иначе сеанс на пустом кошельке закрывался бы через
    секунду со списанием целой минуты в минус.
  - Сеанс офлайн-ПК, закрытый тиком после 240 мин тишины, рассчитывается на момент последнего признака жизни
    (`max(last_heartbeat_at, last_transition_at)`), а не на «сейчас»: выключенный ПК не должен набирать постоплату.
  - `secondsLeft` завершённого сеанса — 0 (как у мока), `endsAt` — `ended_at`.
  - Офлайн-реплей: сеанс, уже известный этому ПК по `clientSessionId`, возвращается до проверки `tooOld` — повтор
    после долгого офлайна не должен терять уже принятый сеанс.
  - Событие `extended` оплачивается по текущему тарифу сеанса (в `data` тарифа нет) с минутами из `data`; `ended` без
    понятной причины закрывается как `user` (без возврата).
  - Неизвестный логин считается так же, как известный (`login_failures` ключуется по `lower(username)`, §4.2):
    `attemptsLeft` не выдаёт, существует ли имя. Время ответа выровнено холостым PBKDF2.
  - Событие `extended` с чужим для онлайн-продления числом минут (вне 1..1440) только записывается: иначе
    `minutes × 60` переполнял `int`, и пачка списывала бы произвольную сумму за секунды.
  - `refreshToken` игрока — случайная строка, которую сервер не принимает: обновления токена игрока нет (§3.4).
  - Имя гостя — `guest-<номер ПК>-<8 hex>` вместо счётчика мока: без общей последовательности и гонок.
  - `session_events` пока хранит только события агента (`source='agent'`); переходы сервера и кассы — S4.
  - GET/PUT `/users/{userId}/game-settings/{gameId}` и `…/upload-target` отвечают 501 уже в S2 (план — S5): иначе
    агент получил бы fallback-404.
  - Не в S2 (нет вызывающих): команда `extendSession` при продлении кассой (S4, `adminExtend`), хуки автоматизации,
    вебхуки и аудит при открытии/завершении (S4/S5), автоматизация `minutesLeft` по событию `warning` (S5),
    `refreshConfig` по изменению тарифов (S5, CRUD тарифов), PIN персонала в `Seed:Dev` (S4, нужен pepper).

### S3 — игры, обновления, ПК

- **Операции:** `getGames`, `getGame`, `sendLaunchReport`, `getUpdateManifest`, `getPc`; сверх контракта
  `POST /anticheat/report` (204, хранить).
- **Файлы:** `M0003_Catalog.cs`, `Games/*` (+ `CatalogSeed` из `Catalog:GamesSeedPath`), `Updates/UpdateEndpoints.cs`,
  `Agents/PcEndpoints` (`getPc`).
- **Тесты:**
  - `GamesTests` (страницы до 1000, скрытые исключены, порядок `catalog.order`, ETag учитывает `lastPlayedAt`,
    `catalogVersion` = heartbeat, нет `settingsPaths`);
  - `LaunchReportTests` (дедупликация, `lastPlayedAt`);
  - `ManifestTests` (204; 404 channel/component; 400 current);
  - `PcTests` (hwid только своего ПК);
  - `AgentHarness` S3.
- **Выход (тесты):** `AgentHarness` S3: `GameLibrary` реального агента собирает каталог из 2+ страниц и на
  повторном старте получает 304; `ServerClient.GetPcAsync` возвращает `Pc` с `hwid` своего ПК; manifest → 204;
  `Coverage` = 5 операций S3 + `reportAntiCheat`.
- **Отличие реализации:** `GameLibrary` живёт в `ClubShell.Agent` (net8.0-windows, детектор установок Windows) и в
  тестовый хост net10 не грузится; `AgentHarnessS3Tests` повторяет его цикл `RefreshAsync` строка в строку поверх
  реального `ServerClient` (страница 1 по 500 с ETag, остальные без него до `total`, повтор → 304). `zone` в
  `GET /games` входит в ETag, но каталог не фильтрует (как мок): позонного каталога в настройках клуба пока нет.

### S4 — касса, часть 1

- **Операции (17):** `adminLogin`, `adminLogout`, `adminMe`, `adminOverview`, `adminOpenSession`, `adminExtend`,
  `adminEnd`, `adminTopUp`, `adminCommand`, `adminShift`, `adminOpenShift`, `adminCloseShift`, `adminQuote`,
  `adminPcs`, `adminAddPc`, `adminUpdatePc`, `adminDeletePc`.
- **Файлы:** `M0004_Counter.cs`, `Auth/StaffTokens.cs` + `StaffAuthMiddleware`, `Infrastructure/Cors.cs`,
  `Admin/AdminJson.cs`, `Admin/Staff/Login*`, `Admin/Counter/*`, `Admin/Shifts/*`, `Admin/Pricing/Quote*`,
  `Admin/Pcs/*`, `Admin/Control/Audit.cs`, `PcStatusWorker`.
- **Отличия реализации:** режим `staff` проверяется в той же `AgentAuthMiddleware` (ветка `AuthMode.Staff` через
  `StaffTokens`), отдельной `StaffAuthMiddleware` нет; `adminQuote` — в `Admin/Counter`, admin-DTO — в
  `Admin/AdminJson.cs`. 501 операции с `x-roles: [owner]` кассиру отвечает `403 ownerOnly` раньше 501. Занятый номер
  места в `adminAddPc`/`adminUpdatePc` — `400 validation field=number reason=taken` (409 там в контракте нет).
  `PcStatusWorker` в S4 пишет только `telemetry_events kind=pcOffline`; вебхук и `pcIdleMinutes` — в S5. Лимит
  неверных PIN — в памяти по IP, для IPv6 — по /64 (`RateLimit:PinAttempts`/`PinWindowSec`); попытка засчитывается
  до проверки PIN и возвращается при верном PIN, поэтому параллельные запросы лимит не обходят. `429` на
  `adminLogin` ждёт правки контракта (§12.2 п. 4). С D-76 лимит в базе, по клубу и источнику, с клубными лимитами.
- **Тесты:**
  - `StaffAuthTests` (invalidPin, 429 после 5, logout всегда 200, деактивация убивает токены, `ck_` = owner,
    ownerOnly);
  - `CorsTests`;
  - `CounterTests` (порядок проверок §5.2, `{session, charged, balance}`, `transaction` в topup, бонус порога
    half-up 100);
  - `ShiftTests` (409 shiftOpen/noShift, Z по `shift_id`, expectedCash только cash, shortfall-флаг);
  - `PcAdminTests` (одобрение через `maintenance:false`, DELETE при открытом сеансе → 409 pcBusy, удалённый →
    агенту 401);
  - `AdminCommandTests` (онлайн ack, офлайн `agentOffline` + очередь, timeout, `expiresAt`; `adminEnd` ставит
    `endSession`, `adminExtend` — `extendSession charge:false`; `pcStatusChanged` не отправляется);
  - e2e `console.spec.ts` части «вход/карта/смена» против реального сервера.
- **Выход (тесты):** `console.spec.ts`, части «вход/карта/смена», зелёный против реального сервера (job
  `e2e-admin-real`); в `AgentHarness` S4 подключённый агент после `adminOpenSession`/`adminExtend`/`adminEnd`
  получает `sessionUpdated` и команды `extendSession`/`endSession` и сходится с `GET /sessions/current`;
  `Coverage` = 17 операций S4.

### S5 — касса, часть 2

- **Операции (27):** `adminStaff`, `adminAddStaff`, `adminUpdateStaff`, `adminClients`, `adminAddClient`,
  `adminUpdateClient`, `adminBindClientCard`, `adminSetClientPassword`, `adminClientTransactions`,
  `adminRedeemPromo`, `adminSettings`, `adminSaveSettings`, `adminApiKey`, `adminRotateApiKey`, `adminTariffs`,
  `adminAddTariff`, `adminSaveTariff`, `adminDeleteTariff`, `adminProducts`, `adminUpdateProduct`,
  `adminReceiveProduct`, `adminGames`, `adminHealth`, `adminUpdateTicket`, `adminSaveHealthSettings`,
  `adminControl`, `adminReports`.
- **Сверх контракта:** `PATCH /admin/games/{id}` (settingsPaths); `GET /admin/network` и
  `POST /admin/network/clubs` → 501; остальные `/users/{userId}/game-settings*` → 501.
- **Файлы:** `M0005_Admin.cs`, `Admin/{Staff,Clients,Club,Pricing,Stock,Catalog,Health,Control,Reports,Automation,Webhooks}/*`,
  `HealthWorker`, `ClubTickWorker`, `WebhookWorker`, `MaintenanceWorker`.
- **Тесты:**
  - `SettingsTests` (JSON Schema → 400; clamp для control/health; счётчики не затираются; `config_version`/
    `catalog_version` bump → `refreshConfig` с явными флагами подключённым ПК);
  - `ClientsTests` (уникальность username/card без учёта регистра; blacklisted только owner; сброс пароля отзывает
    токены);
  - `PromoTests` (атомарный decrement, один раз на клиента, expired/exhausted);
  - `TariffTests` (soft delete, ETag `/tariffs`);
  - `StockTests` (lowStock-вебхук при пересечении `lowAt`);
  - `HealthTests` (FakeClock + засеянные метрики → тикеты, эскалация, автоматическое обслуживание и возврат);
  - `ControlTests` (7 флагов). Флаги `noShift`/`shortfall` (`adminControl`, `adminReports`) учитывают и строки
    леджера с `shift_id IS NULL`: их получает и строка, записанная во время закрытия смены (§4.3);
  - `ReportsTests` (местные дни для `byDay` и `heat`, выручка = charges − refunds, `days` 0 → 1 и > 90 → 90,
    `topGames` — различные игроки по `launch_reports` за период, `topProducts = []` в v1: заказов нет);
  - `AutomationTests` (`rule_firings` переживает рестарт);
  - `WebhookTests` (SSRF-отказ, повторы);
  - e2e `console.spec.ts` целиком против реального сервера.
- **Выход (тесты):** весь `console.spec.ts` зелёный на реальном сервере (правки спеки — только перечисленные в PR,
  §10c); `Coverage` = 75/75 required + `getBalance`, `reportAntiCheat`, `PATCH /admin/games/{id}`;
  `NotImplementedTests` — ровно 25 операций контракта → 501.
- **Отличия реализации (часть A: персонал, клиенты, промокоды, тарифы, склад):**
  - файлы: `Admin/Staff/StaffAdminEndpoints.cs`, `Admin/Clients/ClientEndpoints.cs`, `Admin/Pricing/{Promo,Tariff}Endpoints.cs`,
    `Admin/Stock/{StockEndpoints,ProductSeed}.cs`, общие проверки полей — `Admin/AdminInput.cs`, DTO — в `Admin/AdminJson.cs`;
  - поиск клиентов `q` сравнивается в приложении, а не SQL `lower()`: при локали БД `C` он не складывает кириллицу;
    список клиентов читается целиком (пагинации в контракте нет);
  - `users.username` — 1–32 символа (M0005 ослабляет CHECK 3–32 из M0002): регистрация на кассе допускает `minLength 1`;
  - тариф: неизвестный день в `timeWindows` → `400 enum` (мок молча отбрасывает), `maxMinutes < minMinutes` →
    `400 maxMinutes range`, пустая зона → `400 zones[i] format`; поля пакета у почасового тарифа отбрасываются;
  - изменение тарифов ставит `refreshConfig {tariffs:true}` всем одобренным ПК клуба (как `PATCH /admin/pcs` в S4), сразу
    уходит подключённым, остальные заберут её в пределах `CommandTtlMin`; ETag `GET /tariffs` меняется сам (хеш списка);
  - журнал: кроме значений `AdminAuditAction` пишутся служебные `staffAdd`, `staffUpdate`, `clientAdd`, `tariffAdd`,
    `tariffSave`, `tariffDelete` (как `pcAdd`/`pcUpdate`/`pcDelete` в S4) — `adminControl` отдаёт только значения enum.
    PIN и пароли в журнал не попадают (`pinChanged`);
  - отключение сотрудника ставит `revoked_at` всем его токенам: повторное включение их не оживляет. Не-UUID `id` →
    `404 staff`;
  - `blacklisted: true` отзывает токены игрока на ПК этого клуба, новый пароль — все его токены и счётчик неудачных входов;
    оба шлют `userRevoked` (`reason` = `blacklisted` | `passwordReset`). Отзыв — удаление строк `user_tokens`, поэтому агент
    получает `401 userToken problem=invalid`;
  - `blacklisted` от кассира → `403 ownerOnly` до разбора тела; `blacklisted: null` и `inStock: null` → `400 format`;
    пароль: пустой → `required`, короче 4 → `min`, длиннее 64 → `max` (как мок);
  - `adminClientTransactions` — по сети (кошелёк сетевой, §4.1); неизвестный или не-UUID клиент → пустой список.
    `visits` — сеансы в этом клубе; уровень ниже первого порога — первый уровень (как мок), без уровней — `1` и `""`;
  - промокод: гость → `404 user`; код стоимостью 0 не пишет строку леджера (`promo_redemptions.op_id` NULL); redeem держит
    строку `clubs` `FOR KEY SHARE` (сериализация с `PATCH /admin/club`, который берёт её `FOR UPDATE`);
  - склад: `lowAt` = 5 (дефолт мока), пока нет `settings.stock.lowAt`; остаток сверх int32 при приёмке → `400 qty max`;
    `GET /shop/products` в v1 — 501, так что ETag агента двигать нечему. Вебхук `lowStock` (часть B) вешается на
    `StockEndpoints.StockChangedAsync` — единственный вызов после изменения остатка, внутри его транзакции;
  - товары (D-14): `ProductSeed` (`Catalog:ProductsSeedPath`) добавляет новые, скрывает пропавшие из файла и возвращает
    вернувшиеся, но не перезаписывает правки кассы (название, цена, остаток). `Seed:Dev` кладёт 12 демо-товаров мока и
    промокод `WELCOME` (10 000 сум, 100 применений).
- **Отличия реализации (часть B: настройки, ключ API, каталог, здоровье ПК, контроль, отчёты, автоматизация, вебхуки):**
  - файлы: `Admin/Club/{ClubSettingsEndpoints,ConfigRefresh,NetworkEndpoints}.cs`, `Admin/Catalog/CatalogAdminEndpoints.cs`,
    `Admin/Health/{Health,HealthEndpoints,HealthWorker}.cs`, `Admin/Control/ControlEndpoints.cs` (там же `ControlAlerts`),
    `Admin/Reports/ReportsEndpoints.cs`, `Admin/Automation/{Automation,ClubTickWorker}.cs`,
    `Admin/Webhooks/{Webhooks,WebhookWorker}.cs`, `Infrastructure/{ContractSchemas,MaintenanceWorker}.cs`; таблицы
    дописаны в `M0005_Admin` (`automation_rules`, `rule_firings`, `webhooks`, `webhook_outbox`, `health_tickets`);
  - ключ `ck_` (§3.5): вместо `clubs.api_key text` — `api_key_hash` (HMAC-SHA256 на pepper PIN, сравнение в постоянном
    времени) и `api_key_sealed` (AES-GCM, ключ выводится из того же pepper): в БД открытого ключа нет, а
    `GET /admin/club/api-key` по-прежнему его показывает. Ключа нет, пока владелец его не прочтёт: первый `GET` создаёт его
    (мок создаёт вместе с клубом). Ответы с ключом — `Cache-Control: no-store`; ротация пишется в журнал `apiKeyRotate`
    без ключа. Потеря pepper делает ключ недействительным (как и PIN);
  - JSON-схема: сервер берёт `contracts/openapi.json` и JsonSchema.Net (как тесты); `field` — самый глубокий
    несовпавший путь (`zones[0].color`), `reason` по ключевому слову (`required`, `format` для type/pattern/format, `enum`,
    `min`, `max`, иначе `schema`). Проверка идёт по одному запросу за раз (реестр схем не потокобезопасен). Сверх схемы:
    код промокода 1–32 символа и уникален без учёта регистра, id правил и вебхуков уникальны и ≤ 64 символов →
    `400 taken`/`max`/`required` на элементе;
  - документ `GET /admin/club`: незаданный раздел отдаётся значением, которое сервер реально применяет (цены 100 %,
    `features` — как уходят агенту, `stock.lowAt` 5, `notifications.bigTopupAt` 20 000 000, `control` — дефолты мока,
    `branding.clubName` — имя клуба);
  - счётчики (OQ-12): у оставшихся промокодов `used`/`usesLeft`, у правил `fired`/`lastFiredAt`, у вебхуков
    `lastStatus`/`lastAt` из тела игнорируются; новый элемент берёт присланные (контракт `AdminAutomationRuleInput`:
    «сохраняются как есть»). Порядок промокодов — порядок создания (в PATCH — порядок в теле);
  - версии растут только при реальном изменении раздела (сравнение JSON), а не при его присутствии в теле, как в моке;
    `refreshConfig` уходит только подключённым ПК (§5.9); тарифы (часть A) по-прежнему ставят его всем одобренным;
  - `shell.club` агента теперь из настроек: `branding` (без него — имя клуба), живые на местную дату баннеры, `rulesText`;
    `ClubTickWorker` раз в минуту сравнивает хеш живых баннеров (`clubs.banners_hash`) и при смене поднимает
    `config_version`; первый хеш клуба только записывается;
  - `GET /admin/games` отдаёт сверх `AdminGame` поле `settingsPaths` (его читает касса); `PATCH /admin/games/{id}` —
    только владелец, не-массив → `400 format`, нет поля → `required`, мусорные пути отбрасываются как в моке, пустой
    список = `NULL`; поднимает `catalog_version` и шлёт `refreshConfig {games:true}`. Тоже сверх контракта — свои игры
    владельца: `POST /admin/games` (id сервера), `PUT /admin/games/{id}` (как запускается и выглядит; теги, популярность,
    античит сида остаются; `404 game`), `DELETE /admin/games/{id}` (мягко; неизвестная — `200`, как тарифы). `exe` — полный
    путь к `.exe` (диск или UNC, кавычки снимаются), иной лаунчер — `launcherAppId` (Steam — цифры; обложка и арт из CDN
    Steam, если своей нет); категории — до 5 ключей киоска. Любая правка владельца (и пути настроек) ставит
    `games.origin = 'club'` (M0007): сид на старте трогает только `origin = 'seed'`. `GET /admin/games` отдаёт сверх
    `AdminGame` ещё `launcherAppId`, `exePath`, `args`, `description`, `custom`. `/admin/network` и
    `/admin/network/clubs` — `501` владельцу, кассиру раньше `403 ownerOnly`;
  - журнал: сверх enum пишутся `settingsSave`, `apiKeyRotate`, `healthSettings`, `gameSettingsPaths`, `gameAdd`,
    `gameSave`, `gameDelete`; `adminControl`
    отдаёт только значения `AdminAuditAction`, `meta` — только скалярные поля;
  - здоровье: часовые корзины в UTC; FPS считается по сэмплам с `fps > 0` (доли «занятого часа» у агента нет);
    `health_tickets` хранит `pc_name` и `params` (вместо `issues`), `put_maintenance` = `autoMaintenance`. С
    `autoMaintenance` ПК с нерешённым high-тикетом выводится в обслуживание на любом проходе воркера, как только он
    `free` (мок — только в момент открытия/эскалации); офлайн-ПК не трогается. Переоткрыть решённый тикет, когда по той же
    проблеме открыт новый, — `400 status taken`;
  - контроль: `days` не число → 7, иначе в 1–90 (0 → 1; мок превращает 0 в 7); `noShift` дополнительно строится по
    операциям леджера кассира (`staff_id` задан) с `shift_id IS NULL`, если журнал этой операции (тот же клиент, ±2 с) уже
    не дал флаг: id такого флага `noShift:<op_id>`. `suspicious` — при недостаче на закрытии и ровно на
    `earlyEndsPerShift`-м раннем возврате смены (как мок);
  - отчёты: период — `days` местных суток до сегодня включительно от местной полуночи; `byDay` — ровно `days` строк;
    `topGames` — только успешные запуски (`result.ok`), как `lastPlayedAt`; `heat` шагает по целым часам от начала
    сеанса, как мок;
  - автоматизация: `visitCount` — этот визит = прежние сеансы клиента в клубе + 1; каждое срабатывание — своя транзакция
    после commit действия с записью в `rule_firings` (все триггеры, не только денежные), поэтому рестарт не повторяет;
    `minutesLeft` — только `active` предоплата; `pcIdleMinutes` — отрезок простоя считается с первого прохода, видевшего ПК
    свободным, и после рестарта начинается заново; `bonus` 0 и действия над ПК без ПК пропускаются, но срабатывание
    считается. Сообщение правила — от имени клуба (`branding.clubName`);
  - вебхуки: исходящий ящик в транзакции события; повторы через 10 с, 60 с, 5 мин, потом отказ; адрес вне публичных
    (loopback, RFC 1918, CGNAT, link-local/metadata, ULA, multicast, IPv4-mapped) отклоняется без запроса,
    `lastStatus = 0`, без повторов; проверка повторяется на реальном адресе соединения (защита от DNS-rebinding),
    редиректы не следуются; в лог — только хост. `lowStock` — при пересечении `lowAt` сверху вниз, а не на каждом
    изменении ниже порога;
  - `MaintenanceWorker`: токены агента/игрока/QR удаляются через сутки после истечения (до этого агент получает
    `expired`, а не `invalid`), журнал `rule_firings` и отработанный `webhook_outbox` — через 30 дней;
  - e2e: против реального сервера ожидаемо не проходят места спеки, где она проверяет мок: сеть клубов (`501`, D-19),
    симулятор телеметрии в «Состоянии ПК» (без симуляции, §8), свободные места и игры CS2/Rust, которых нет в
    `Seed:Dev` (ПК без агентов — `offline`, каталог — из `data/games.json`). Какие правки спеки принять — решает лид.
  - Q-10, Q-11, Q-12 не тронуты;
  - после ревью исправлено: (1) `blacklisted` — только владельцу в любом регистре ключа (`AdminInput.Has` без учёта
    регистра и проверка по привязанному значению); (2) последний активный владелец не отключается (`400 active lastOwner`,
    блокировка активных владельцев в транзакции; `lastOwner` — сверх списка `reason` в `BadRequest`, `details` свободный);
    (3) клиент, созданный сразу с группой скидки, пишет `clientGroup` в журнал, как PATCH; (4) выбросы телеметрии
    (температура вне 0–150 °C, FPS > 1000) не попадают в средние здоровья и не роняют `adminHealth`/`HealthWorker`;
    (5) SSRF-проверка вебхука разворачивает IPv4 из NAT64 (`64:ff9b::/96`, `64:ff9b:1::/48`), 6to4 и `::/96`, `100::/64`
    и `2001:db8::/32` отклоняет целиком; (6) `role = admin` не клиент для пароля, карты и правки профиля (`404 user`).
    Открытые вопросы по итогам ревью: Q-13 — Q-15 (не реализованы).

### S6 — CI, развёртывание, документация

- **Файлы:**
  - `server/Dockerfile` (multi-stage `mcr.microsoft.com/dotnet/sdk:10.0` → `aspnet:10.0`, non-root, `/app/data`
    volume);
  - `server/compose.yaml` (`postgres:18` + сервер + volume `data`, healthcheck);
  - `.github/workflows/server.yml` (добавить build образа, job `e2e-admin-real`);
  - `server/README.md` (запуск, конфиг, секреты, reverse-proxy: TLS, `ForwardedHeaders`, путь не переписывать,
    WS upgrade; ротация JWT-ключа, enrollment-ключа, `ck_`; резервное копирование `data/` — без pepper все PIN
    недействительны; отличия от мока);
  - `docs/SERVER_API.md` ссылается на этот DESIGN;
  - `server/railway.toml` (Q-7: прод на Railway, регион EU West, Амстердам) — см. «Railway» ниже.
- **Railway** (проверено по докам Railway 2026-09; §12.1 D-23):
  - `railway.toml`:
    - `[build] builder = "DOCKERFILE"`, `dockerfilePath = "server/Dockerfile"`,
      `watchPatterns = ["server/**", "src/ClubShell.Contracts/**", "Directory.*.props", "global.json"]`;
    - `[deploy] healthcheckPath = "/health"`, `healthcheckTimeout = 120`, `restartPolicyType = "ALWAYS"` (D-135).
  - Настройки сервиса:
    - Root Directory — корень репозитория (Dockerfile берёт Contracts), config path `/server/railway.toml`;
    - 1 реплика;
    - автодеплой из `main` с «Wait for CI»;
    - volume на `/app/data`: ключ JWT, pepper PIN, seed-JSON.
  - Volume закрепляет D-20. Railway не запускает два деплоя сервиса с volume одновременно и не даёт ему реплик.
    Поэтому старый инстанс останавливается до старта нового, и `CSHub` не упирается в предыдущий. Цена — короткий
    простой на каждом деплое. Агенты переподключаются сами, команды лежат в БД и доставляются повторно (§6).
  - PostgreSQL — сервис Railway в том же проекте. Строку подключения собирают ссылками, без парсинга URL в коде:
    `ConnectionStrings__Club=Host=${{Postgres.PGHOST}};Port=${{Postgres.PGPORT}};Username=${{Postgres.PGUSER}};Password=${{Postgres.PGPASSWORD}};Database=${{Postgres.PGDATABASE}}`
    (приватная сеть Railway).
  - Переменные: `Proxy__ClientIpHeader=X-Real-IP`, `Club__EnrollmentKey`, `Club__OwnerPin` (с D-77 лучше не задавать:
    PIN владельца — в файле на volume),
    `Cors__AllowedOrigins__0=<origin кассы>`, `ASPNETCORE_ENVIRONMENT=Production`.
  - Край Railway должен перезаписывать присланный клиентом `X-Real-IP`: по `Proxy:ClientIpHeader` работает лимит
    неверных PIN (§3.6). Проверка — IP в строке лога `Wrong staff PIN from …` после запроса с поддельным заголовком
    (PILOT §1 п. 3): «6 поддельных заголовков → 429» не отличает перезапись от одного адреса прокси на всех.
  - WS: Railway не ограничивает длительность и простой WebSocket. HTTP-запрос живёт до 15 мин, тело загружается
    до 5 мин, лимит — 10 000 одновременных соединений.
  - Бэкапы: автоматические бэкапы volume и у Postgres, и у `/app/data` (тариф Pro). Без pepper все PIN
    недействительны, без ключа JWT агенты один раз делают refresh (§3.2). README описывает восстановление.
  - Обновления агента (когда `getUpdateManifest` перестанет отвечать 204): MSI лежат в GitHub Releases или S3,
    сервер отдаёт только манифест. Отдавать файлы через Railway нельзя из-за лимита HTTP в 15 мин и платного
    egress.
  - TLS: сертификат Railway на `*.up.railway.app` и на домен клуба (CNAME). В README — чек-лист первого деплоя:
    проект, Postgres, сервис, volume, переменные, домен, `ServerUrl` в MSI агента.
- **Тесты:** smoke в CI — `docker compose up`, `/health`, register тестовым агентом. Отдельный тест: при заданном
  `PORT` Kestrel слушает этот порт, `Proxy:ClientIpHeader` меняет `RemoteIpAddress`, а без настройки заголовок
  игнорируется.
- **Выход (тесты):** smoke-job в CI: `docker compose up -d` → `/health` 200 за ≤60 с → `TestAgent` (§10.0)
  против контейнера, с `Club__EnrollmentKey` и `Club__AutoApprovePcs=true` в окружении smoke, регистрируется и получает 200 на heartbeat → `docker compose
  down -v`. Сам деплой на Railway не входит в критерии выхода CI: первый деплой проходит по чек-листу README
  вместе с владельцем (нужен его аккаунт Railway и домен).

- **Отличия реализации:**
  - Smoke против контейнера — `server/scripts/smoke.sh` (curl, openssl, jq), а не `TestAgent`: `TestAgent` привязан к `ServerFixture`
    (сервер в памяти) и берёт время у его `FakeClock`. Скрипт делает то же: `/health` (≤ 60 с) → register (`X-Club-Key`,
    `Club__AutoApprovePcs=true`) → подписанный heartbeat (HMAC-SHA256 по `timestamp + METHOD + target + sha256(body)`, ключ —
    `signingSecret` из base64) → 200. Скрипт проверен локально на собранном сервере и временной базе; образ и compose проверяет
    job `docker-smoke` (на машине автора Docker не было).
  - Отдельный тест `PORT` / `Proxy:ClientIpHeader` появился в S0: `HostingTests`.
  - Job `docker-smoke` не ждёт job `server` (идёт параллельно); `up --wait` ждёт healthcheck до 90 с (сборка образа не входит).
  - `railway.toml` добавляет `numReplicas = 1` и в `watchPatterns` — `config/policies.example.json` и `nuget.config`: из них
    собирается образ.
  - Healthcheck сервера в compose — `bash` и `/dev/tcp`: в образе `aspnet` нет curl, а `sh` (dash) не умеет `/dev/tcp`.
  - Volume PostgreSQL 18 монтируется в `/var/lib/postgresql`, а не в `.../data`: с 18-й версии образ хранит кластер в
    подкаталоге версии.
  - Railway монтирует volume от root, процесс в образе идёт от `app`: при отказе записи в чек-листе README — переменная
    `RAILWAY_RUN_UID=0`. Не проверено на Railway.
  - Стартовые каталоги: `config/games.example.json` (15 игр, обложки Steam с CDN Steam) и `config/products.example.json`
    (12 товаров) копируются в образ как `seed/*.example.json` и включаются переменными `Catalog__GamesSeedPath` /
    `Catalog__ProductsSeedPath`; по умолчанию пути остаются `data/*.json` (D-14 не меняется). Тест `SeedExamplesTests`
    грузит оба файла и читает их как агент и как касса.
  - В образ не попадают `appsettings.Development.json` и `Properties/`: `server/Dockerfile.dockerignore` (BuildKit) пропускает
    только то, что копирует Dockerfile. Файлы: `server/.env.example` (переменные compose), `server/Dockerfile.dockerignore`.

### Платформа (после S6): несколько клубов на сервере

- **Зачем:** один сервер на Railway для всех клубов; владельцу забытый PIN сбрасывает оператор, а не правка базы.
- **Сервер:** `/api/v1/platform/clubs` — список, создание (клуб в своей сети + владелец + ключ для ПК), `PATCH` (название, код,
  `disabled`), новый ключ для ПК (прежний остаётся `prev`), владельцы и их PIN. Режим `AuthMode.Platform`: `Bearer
  Platform:AdminKey` (≥ 24 символов, иначе платформа выключена и отвечает 404), сравнение хешей за постоянное время. CORS — как у
  кассы. Аудит в журнал клуба не пишется (действие не сотрудника), только лог сервера без секретов.
- **Вход кассы:** `POST /admin/login` принимает необязательный `clubCode` (сверх контракта, §12.2 п. 13): PIN ищется в клубе кода;
  без кода — в единственном клубе, при нескольких — `400 validation field=clubCode reason=required`. Неизвестный код и выключенный
  клуб — как неверный PIN (`401 invalidPin`, попытка засчитывается): по ответу не узнать, какие коды есть. Токены персонала и ключ
  `ck_` выключенного клуба не принимаются.
- **Данные:** M0006 — `clubs.code` (3–12 букв и цифр, уникален); первый клуб получает код при старте. `Club:EnrollmentKey` пишется
  в первый клуб только если задан (иначе ключ, выданный платформой, стирался бы перезапуском).
- **Отличие:** регистрация агента выключенного клуба — `403 clubDisabled`, как и раньше; уже зарегистрированные агенты работают
  (выключение не отзывает их токены).

### Касса: смена и выбор клиента (после S6)

- **Зачем:** касса «неудобна»; как в SENET — деньги только в открытой смене, клиента ищут, X/Z — по способам оплаты.
- **Смена:** `adminTopUp`, `adminOpenSession`, `adminExtend` без открытой смены клуба — `409 conflict`, `details.reason =
  shiftClosed`, ничего не записано (ни строки леджера, ни журнала, ни ключа идемпотентности). Проверка — обычное чтение
  первым в транзакции действия: `shifts` по-прежнему блокирует последним `Ledger` (§4.4). Пополнение, гонящееся с
  закрытием, `Ledger` отклоняет там же (`LedgerLine.ShiftRequired` → `409 shiftClosed`, откат всей операции); списание —
  получает `shift_id NULL`, как раньше (§4.3, флаг `noShift`). `adminEnd` смены не требует — он только возвращает на
  баланс. Ключ API клуба (`ck_`, интеграции — без кассира и ящика) не проверяется: его строки попадают в открытую смену,
  если она есть.
- **Оплата вместе с сеансом:** `adminOpenSession` и `adminExtend` принимают необязательное `payment {amount, method}`
  (`method` обязателен, `amount` 1…100 000 000 тийин, как у `adminTopUp`). Пополнение (с бонусом по порогам, журналом,
  `bigTopup`) проводится в той же транзакции перед открытием или продлением: отказ (чёрный список, комендантский час, занятый
  ПК, `402` после смены цены) откатывает и деньги. Продление сначала блокирует сеанс, потом кошелёк (§4.4); открытие
  блокирует кошелёк до вставки сеанса — дедлок возможен только со входом того же игрока в киоске в тот же миг, Postgres
  отклонит одну из двух. Автоматизация пополнения (`topupAtLeast`) — после коммита, как у `adminTopUp`.
- **X/Z:** `AdminShiftTotals.topUpByMethod {cash, card, payme, click, uzum, other}` (`other` — пополнения без способа,
  касса таких не пишет); `topUpOther` = всё, кроме `cash`, `expectedCash` — по-прежнему только наличные. Z, сохранённый
  до разбивки, читается с `cash = topUpCash`, `other = topUpOther` (касса тогда способ не слала — всё наличные).
- **Выбор клиента:** `GET /admin/clients/lookup?q=` (кассир и владелец) — до 8 `{id, displayName, username, phoneTail,
  balance, bonus, cardId, playing: {pcId, pcName} | null, blacklisted}`. Порядок: карта (без учёта регистра) или логин целиком; начало
  логина или слова имени; вхождение в имя или логин; вхождение в цифры телефона клуба («4521» находит +998 90 123 45 21);
  внутри — последняя активность (`greatest(last_seen_at, wallets.updated_at, created_at)`). `q` короче 2 символов — 8
  последних активных. Клиенты — как у `adminClients` (без гостей, удалённых и учёток персонала; чёрный список не
  скрывается, `blacklisted` — касса делает такого клиента серым), сравнение в памяти по той же причине (`lower()` при
  локали C не сворачивает кириллицу). `playing` — открытый сеанс клиента в этом клубе.

### Касса, часть 2 (после «Касса: смена и выбор клиента»)

- **Зачем:** гость с улицы, постоплата с кассы, пакеты карточками, внесение и изъятие наличных, лента операций смены и
  чеки. Решения — D-24..D-51 (§12.1); всё за пределами контракта перечислено в §12.2 п. 15. Агент и шелл не меняются.
- **Гость с улицы** (D-24, D-48): `POST /admin/sessions/guest` (`adminOpenGuestSession`, `Idempotency-Key` обязателен;
  ключ API клуба — `403 staffOnly`) `{pcId, tariffId, minutes, prepaid?, displayName? (1–32), payment?}` создаёт временного
  гостя (`Auth/Guests.cs`, как киоск: `guest-<номер ПК>-<8 hex>`, имя по умолчанию «Гость N») и его сеанс в одной
  транзакции: идемпотентность → блокировка ПК → смена → гость → точная цена (`409 priceChanged {total}`, если оплата ≠
  цене сейчас) → пополнение без бонуса → `CreateAsync` (`origin='cashier'`). Цена — та же, что `adminQuote` без
  `userId`: гость с улицы считается покупателем с нулевыми тратами (уровень лояльности от 0 со скидкой действует и
  на него, как на новую учётку гостя), иначе касса платила бы цену без скидки и получала `priceChanged` бесконечно. Предоплата требует `payment`, постоплата
  его запрещает и подчиняется `limits.guestPostpaid`/`guestDebtLimit`. Любой отказ откатывает учётку: ни гостя, ни денег,
  ни журнала. С D-96 у места есть код входа из четырёх цифр: хранится только его хеш (`sessions.guest_code_hash`), сам
  код — один раз в ответе (`guestCode`); гость вводит его на экране входа этого ПК (§3.4). Ответ `201 {session, charged,
  balance, user, payment, guestCode}`.
- **Постоплата с кассы** (D-30..D-32): необязательное `prepaid` (по умолчанию `true`) в `adminOpenSession`; `minutes`
  остаётся обязательным (касса шлёт 60, сервер для постоплаты и пакета его игнорирует). `payment` с `prepaid:false` —
  `400 field=payment reason=postpaid`; пакет с постоплатой — `400 field=prepaid reason=package` (кроме офлайн-реплея).
  Клиент играет в минус только до `limits.memberDebtLimit` (тийины; нет или 0 — `Sessions:PostpaidCreditLimit`, то есть 0:
  только пока хватает баланса); это же правило — у тика и `resume` (`SessionService.PostpaidLimit`). Открытие постоплаты
  блокирует открытую смену `FOR SHARE` (нет — `409 shiftClosed`), и её id идёт в журнал.
- **Ответы** (за пределами контракта, лишние ключи контракт допускает): открытие — `user {id, displayName, role}` и
  `payment {transaction, bonus}` (если платили); продление — `payment`; завершение — `balance` после расчёта (минус — долг),
  `user` и для временного гостя `payable` (сколько можно выдать наличными сейчас). Отсутствующее значение — ключ опущен.
- **Долг** (D-33, D-34): `adminTopUp {settleDebt:true}` принимает ровно `−balance` в тийинах (`409 debtChanged {debt}`;
  долга нет — `409 noDebt`): без бонуса, без `bigTopup`, без `topupAtLeast`; в журнале `topUp` с `meta.debt` (в ленте —
  `debtPaid`). Обычное пополнение даёт бонус по порогам только с суммы сверх долга (D-35); временный гость бонусов не
  получает ни по порогам, ни от правил автоматизации (D-36: правило срабатывает и считается, но не начисляет).
- **Выдача гостю** (D-37, безопасное умолчание): `POST /admin/wallet/payout {userId, amount, method?:'cash'}`
  (`Idempotency-Key` обязателен, только сотрудник): `payable = max(0, min(баланс, Σ refund − Σ выдач, Σ наличных topUp − Σ
  выдач))` по леджеру гостя под блокировкой кошелька; сумма должна быть ровно `payable` (`409 payableChanged {payable}`).
  Только временный гость (`409 notGuest`) без открытого сеанса (`409 guestPlaying`), в открытой смене, и ящик должен её
  вмещать (`409 cashShort {available}`). Возврат за неиспользованное время по-прежнему только при завершении кассой
  (D-50): «Выйти» на ПК оставляет время неиспользованным.
- **Списание долга** (SHELL_CHANGES 90): `POST /admin/wallet/write-off {userId, amount, reason}` (`Idempotency-Key`
  обязателен): владелец или кассир с отметкой «Списание долгов» (`staff.debt_write_off`, M0020; иначе `403
  writeOffNotAllowed`); ровно долг (`409 debtChanged {debt}`, нет долга — `409 noDebt`), не во время сеанса (`409
  sessionOpen`: постоплата списывается в конце), причина 1–200 символов. Леджер: `adjustment` +долг без способа оплаты,
  `meta.kind = debtWriteOff` — ни наличных, ни выручки, «В кассе» то же; X/Z — `writeOffs`/`writeOffCount`, «Отчёты» —
  `totals.writeOffs`. Журнал — `debtWriteOff` (автор, сумма, причина, последний сеанс игрока). Смена не нужна.
- **Пакеты** (D-38, D-39): `adminQuote` отдаёт ещё `rule` (`tariffZone | tariffTime | null`, `SessionService.TariffRule`)
  и `minutes` (у пакета — его минуты). Продление пакетом продаёт его минуты, в журнале — реально купленные минуты, цена и
  оплата; продление почасовым тарифом переключает сеанс на него.
- **Наличные** (D-40, D-41): `POST /admin/shift/cash {kind: in|out, amount 1…10 000 000 000, reasonCode: change|collection|
  expenses|other, note?}` (`Idempotency-Key` обязателен; `note` 3–200 обязателен для `other`) — строка `cash_movements` и
  журнал `cashIn`/`cashOut` в одной транзакции. Изъятие: смена `FOR NO KEY UPDATE`, не больше ожидаемого ящика (`409
  cashShort {available}`), с `limits.cashOutOwnerOnly` — только владелец (`403 ownerOnly`), от `notifications.bigTopupAt` —
  событие `suspicious`. Ответ `{movement, expectedCash}`. `AdminShiftTotals` получает `cashIn`, `cashOut`, `payouts`,
  `apiCash` (старые Z читаются с нулями), `AdminShift` — `expectedCash` и `closedBy` (D-42).
- **Лента операций** (D-43, D-44): `GET /admin/shift/operations?shiftId=&before=&limit=&kinds=` — журнал смены по индексу
  `audit_entries_shift`, новые сверху, курсор `before` = base64url `at|id`, `limit` 1–200 (50). Оплаченное открытие или
  продление — одна строка (`paid`, `quote`); его `topUp` с `meta.forSession` в ленте скрыт, но Control его читает.
  `drawer` — знаковое влияние строки на ящик (наличные сотрудника), сумма по смене = `expectedCash`. Кассир читает открытую
  и последнюю закрытую смену, владелец — любую (`403 ownerOnly`). `today` — местный день клуба по способам оплаты,
  выдачи, время и магазин. Строка несёт ещё `package` (открытие и продление: продан пакет — копия чека пишет, что время
  пакета не возвращается) и `movementId` (внесение и изъятие: № копии слипа — как у оригинала). Время в журнале хранится
  с точностью до миллисекунды (как всё время, `DapperSetup`), поэтому курсор с миллисекундами точен: строки одной
  миллисекунды различает `id`. `cashIn`, `cashOut`, `payout` — вне перечня `AdminAuditAction`, поэтому `adminControl` их пока
  не показывает.
- **Карта зала** (D-49): `seats[].signedIn` — у игрока сеанса есть живой токен этого ПК («ждёт входа», часы уже идут);
  `guestDebts[]` с `role` и долгами клиентов; новый `guestRefunds[] {userId, displayName, balance, payable, pc, endedAt}`.
- **Игра на месте** (D-71, касса F «Командный центр»): `seats[].game {id, title, coverUrl, heroUrl} | null` — самая
  поздняя по `startedAt` игра из `runningGames` последнего heartbeat ПК (`pcs.last_heartbeat`), если его
  `currentSessionId` — открытый сеанс этого ПК (`id` или `client_session_id`) и ПК занят или заблокирован; игра — из
  каталога этого клуба, пустой `coverUrl` — `null`. Один дополнительный SELECT на опрос (индекс `sessions_open_pc` и
  PK игр), без миграции и нового агента; игра появляется и пропадает с опозданием до одного heartbeat (30 с).

### Касса, часть 3 (после «Касса, часть 2»)

- **Зачем:** бар на кассе, пересадка игрока на другой ПК, окно «Позвать администратора», команды нескольким ПК сразу.
  Решения — D-52..D-70 (§12.1); всё за пределами контракта перечислено в §12.2 п. 16. Новый установщик не нужен: всё
  работает с агентом и шеллом 1.0.16. Миграция M0009.
- **Продажа** (D-52..D-55): `POST /admin/shop/sales` (только сотрудник — ключ API `403 staffOnly`; открытая смена — иначе
  `409 shiftClosed`; `Idempotency-Key` обязателен со строгой проверкой тела, D-70) `{saleId, items: [{productId, qty 1..99}]
  (1..20 разных товаров), total (1..100 000 000), userId?, pcId?, payment?: {method: cash|card|payme|click|uzum, amount ==
  total}}`. `saleId` — UUID, который касса делает один раз на корзину, — первичный ключ продажи: занятый — `409 conflict
  saleExists {sale}`, ничего нового не проводится. С `payment` — продажа способом: строки `shop_sales`/`shop_sale_lines`,
  кошелёк не трогается, `userId` только называет покупателя (клиент или гость) в чеке и ленте и в `lifetime_spent` не идёт.
  Без `payment` — с баланса `userId` (обязателен): строка `purchase` на −total; «можно потратить» = баланс, а при открытой
  постоплате — баланс − max(0, `Frozen(снимок, used(now)+60 с)` − `charged_total`) (простое чтение без блокировки сеанса),
  иначе `402 insufficientFunds {required, available}`. Порядок в транзакции: смена → `saleId` → кошелёк (`FOR UPDATE OF w`,
  продажа с баланса) или чтение покупателя → строки товаров по id (условный `UPDATE`, D-54: `409 outOfStock {productId,
  available}`, у `time` — `409 notSellable {productId}`) → сравнение с `total` (`409 priceChanged {total, prices[{productId,
  price}]}`, деньги — `Money`) → деньги и строки → журнал `shopSale` (`amount` = total, `meta {saleId, method, lines,
  balance}`) → `lowStock` при пересечении порога. Любой отказ откатывает всю корзину. Ответ `201 {sale {id, at, shiftId,
  method, total, staffName, user|null, pc|null, lines[{productId, title, qty, price, amount}]}, balance: Money|null,
  products: Product[], expectedCash}` (суммы продажи — тийины). После commit — `walletUpdated` у продажи с баланса.
- **Аннулирование** (D-56): `POST /admin/shop/sales/{id}/void {reasonCode: mistake|returned|defect|other, note?}` (3–200
  символов, для `other` обязательна; `Idempotency-Key` обязателен, строгий). Только целиком; строка продажи `FOR UPDATE`
  (`404 sale`, второе — `409 alreadyVoided`); кассир — в течение 15 минут (`403 forbidden reason=voidWindow {minutes: 15}`),
  владелец — когда угодно. Продажа способом — только в своей смене (`409 saleShiftClosed`), наличными — с сильной
  блокировкой смены последней и не больше ящика (`409 cashShort {available}`). Продажа с баланса — в любой открытой смене:
  строка `purchase` на +total в текущей смене. `defect` не возвращает на склад, остальные — `stock_qty + q` отслеживаемых
  товаров (`in_stock` не трогается). Строка `shop_sales` вида `void` попадает в открытую смену. Журнал `shopVoid`;
  `suspicious` — аннулирование не меньше `notifications.bigTopupAt` и в момент, когда аннулирования этого кассира в смене
  достигают `control.earlyEndsPerShift`. Ответ `200 {void {id, at, saleId, saleAt, method, total, reasonCode, note,
  staffName}, balance, products, expectedCash}`.
- **Деньги смены** (D-57): X/Z — `shop` (бар за вычетом аннулирований), `shopByMethod`, `shopVoids`, `shopVoidCount` (старый
  Z — нули); `expectedCash` += `shopByMethod.cash`; вебхук `shiftClosed` и Z добавляют «бар нал.» и «аннулировано N на M».
  `today.shopByMethod {cash, card, payme, click, uzum}` — деньги бара способами за вычетом аннулирований, `today.taken`
  включает их, `byMethod` — по-прежнему только пополнения, `shop` — все товары. Отчёты: `byDay[].shop` и `totals.shop` с
  продажами способами, `topProducts` — до 8 товаров периода по выручке, аннулированные продажи не считаются.
- **Лента** (D-68): виды `shopSale`, `shopVoid`, `sessionMove`; новые поля строки (необязательные, в конце): `saleId`,
  `method`, `lines [{title, qty, price}]`, `voided` (продажа), `voidOfAt` (аннулирование), `fromPc {id, name}` (пересадка).
  Продажа: `paid` — деньги способом, `charged` — с баланса; аннулирование: `paid` — отданные деньги способом; `drawer` —
  +total наличной продажи, −total её аннулирования, 0 для баланса. Сумма `drawer` по смене = `expectedCash`.
- **Товары кассы** (D-54, D-58): `POST /admin/products {title 1..80, category, price, stockQty?, inStock?}` (владелец, `201
  {product}`, `source='desk'`, журнал `stockCreate`, ключ необязателен), `DELETE /admin/products/{id}` (владелец, мягкое
  удаление с `deleted_by='desk'`, `{ok: true}`, журнал `stockArchive`). `PATCH` принимает `expectedStockQty` (вместе со
  `stockQty`): количество успело измениться — `409 conflict stockChanged {stockQty}`. `ProductSeed` удаляет только свои
  (`source='seed'`, `deleted_by='seed'`) и возвращает только удалённое им самим.
- **Пересадка** (D-59..D-61): `POST /admin/sessions/move {fromPcId, sessionId?, toPcId, tariffId?}` (только сотрудник,
  ключ обязателен, строгий). Блокировки обоих ПК по возрастанию id, затем строка сеанса: нет открытого сеанса на
  `fromPcId` (или он уже ушёл) — `409 sessionMoved`, `ending` — `409 sessionEnding`. Целевой ПК: живой ПК клуба, не на
  обслуживании (`403 policyDenied pcMaintenance`), не офлайн (`409 targetOffline`), свободен (`409 pcBusy {pcId}`; гонку с
  созданием сеанса решает `sessions_open_pc`), и его агент не держит сеанса, неизвестного серверу (`409
  targetHasLocalSession`: `offlineQueue > 0` или `currentSessionId`, которого нет ни в `sessions.id`, ни в
  `client_session_id`). Тариф (D-60): предоплата оставляет тариф, если его зоны пускают в зону цели, иначе нужен почасовой
  тариф зоны (`409 tariffZone {zone}`, неподходящий — `403 policyDenied tariffZone`, пакет — `400 tariffId package`);
  постоплата сохраняет замороженную цену (`tariffId` — `400 postpaid`). Перенаправляется `sessions.pc_id`; купленное и
  использованное время, часы, списания и предупреждения остаются, строк леджера нет; `locked` → `active`, `paused`
  возобновляется (постоплата — с проверкой средств, `402`). Событие `staff`/`moved`, журнал `sessionMove`
  (`detail` «PC-05 → PC-07»). Другие игроки целевого ПК выводятся (`seatTaken`), токен игрока на старом ПК удаляется. Ответ
  `200 {session, from {pcId, name}, to {pcId, name}, tariffChanged, user, signedIn: false}`. После commit: `seatTaken`,
  сеанс новому ПК, «вид завершения» старому, `userRevoked seatMoved`. Старый ПК: `/end` — §5.7 п. 8, `/events` — §5.12,
  «Гость» на новом ПК входит в пересаженный сеанс временного гостя (`Guests.DeskGuestOfPcAsync`), тик судит по heartbeat
  нового ПК.
- **Вызов администратора** (D-62..D-64): `callAdmin` реализован (`201 {ticketId, createdAt, queuePosition}`; единственный
  4xx для правильного тела — `403 pcMismatch`). Игрок — из токена, иначе `userId` тела, только если у него живой токен этого
  ПК, иначе игрок открытого сеанса ПК. `admin_calls UNIQUE(pc_id, at)` сводит вызов и его копию из телеметрии в одну
  строку. Телеметрия (`IngestTelemetryAsync`): `callAdmin` с правильной категорией, `at`, `pcId` этого ПК и сообщением до
  500 символов, и `shellClientError` с «[user report] » (категория `problem`, текст обрезается до 500, не больше 5 на ПК в
  час) — каждое под своей точкой сохранения, плохое пропускается с записью в лог, метрики пачки сохраняются; вызов из
  телеметрии старше 30 минут сохраняется закрытым. Повтор после «Иду» (за 10 минут после ответа, который ещё не закрыт;
  открытых нет) сохраняется `acked` с `repeat` и временем того ответа (повторы не продлевают 10 минут) и не звонит; после
  «Закрыть» новый вызов звонит; отчёты о проблеме в этом правиле не участвуют. При открытом вызове — открытым в ту же
  группу. `overview.calls` — открытые и принятые за 12 ч. `POST /admin/calls/{id}/ack {notify?}` принимает этот и более
  ранние открытые вызовы ПК и, если ПК на связи, ставит `message` «Администратор идёт к вам» (`requiresAck:false`, живёт 2
  минуты, язык игрока); `{call, notified}`: `false` — ПК не на связи, `null` — вызов уже был принят или закрыт (другой
  кассой), ничего не отправлено. `POST /admin/calls/{id}/resolve` закрывает этот и более ранние. Журнал `callAck`,
  `callResolve`.
- **Массовые команды** (D-65): `POST /admin/pcs/commands {pcIds ≤100, kind: message|lock|unlock|reboot|shutdown|wake, text?,
  level?, includeBusy?, sessionIds?}` (ключ обязателен, строгий): одна транзакция, точка сохранения на каждый ПК, ответ
  `{batchId, results[{pcId, pcName, outcome: done|queued|noAnswer|failed|skipped, skipped: sessionOpen|offline|notFound|null,
  ack, ended}]}`. Офлайн-ПК пропускаются для `lock`, `reboot`, `shutdown`; занятый ПК для `reboot`/`shutdown` — без
  `includeBusy`; с ним сеанс сначала завершается как «Завершить» (журнал, возврат, вывод гостя, `endSession` перед командой
  питания). `sessionIds` (только с `includeBusy`, ≤100) — сеансы, которые показало подтверждение кассы: завершаются только
  они, другой сеанс на выбранном ПК (игрок сел после подтверждения) — `skipped sessionOpen`. Каждому ПК — запись
  `pcCommand` (`meta {kind, batchId}`). Повтор ключа отдаёт сохранённые результаты до ack (отправленные — `queued`).
- **Включение ПК** (D-82): `kind: wake` — выключенный ПК команду не примет, поэтому пакет Wake-on-LAN на его MAC
  (`pcs.mac_address`) отправляет включённый ПК клуба: сначала из той же сети /24 (широковещательный пакет редко проходит
  через маршрутизатор), из них — наименее загруженный в этом пакете, затем по номеру. Команда `wake {targetMac}` и её ack —
  этого ПК; в результате `via` — его имя, `done` значит «пакет ушёл», а не «ПК загрузился» (ПК появится на карте, когда
  подключится агент). Включённый ПК — `skipped online`, без MAC — `skipped noMac`, нет ни одного включённого — `skipped
  noRelay`. Журнал `pcCommand` пишется на включаемый ПК (`meta {kind: wake, batchId, relayPcId}`).

### SHELL_CHANGES: игровой диск, железо, Riot без Vanguard (после «Касса, часть 3»)

- **Зачем:** п. 9, 21 и 14 SHELL_CHANGES — агенты (с 10da203) уже шлют `gamesVolume` и `antiCheat` в heartbeat, а
  железо — при регистрации и смене, но сервер и касса их не показывали; Riot-игра на ПК без загруженного Vanguard падала
  только при запуске (`antiCheatBlocked`). Только деплой сервера и кассы: без миграции, нового агента и изменения
  `openapi.yaml`.
- **Игровой диск** (D-73): `GET /admin/pcs` (`items[]`) и `GET /admin/health` (`pcs[]`) несут `gamesVolume` —
  `pcs.last_heartbeat -> 'gamesVolume'` как прислал агент (`{owner, mounted?, driveLetter?, since?}`, null-поля опущены);
  `null` — не присылал (нет heartbeat или старый агент). Каждый heartbeat перезаписывает его целиком. Касса: «Состояние ПК» —
  столбец «Игровой диск» (только если хоть один ПК что-то сообщает), «Зал и устройства» — строка у выбранного ПК:
  «подключён с 12:40» (зелёная точка), «не подключён с …» (янтарная), `disklessHelper` — «подключает ClubDiskless»;
  `owner: none`, выключенный ПК и `null` — ничего.
- **Железо** (D-73): «Зал и устройства» показывает у выбранного ПК `hardware` из `GET /admin/pcs` (процессор, видеокарты,
  память, диски, мониторы, Windows); у места без агента — «Нет данных», у консоли и VR без данных — ничего.
- **Riot без Vanguard** (D-74): `GET /games` читает `antiCheat` последнего heartbeat этого ПК; если `vanguardInstalled`
  или `vanguardLoaded` — `false`, из списка выпадают игры с эффективным античитом Vanguard (как
  `GameLaunchService.EffectiveAntiCheat` агента: `antiCheat = vanguard` или `launcher = riot` при `antiCheat = none`).
  Если политика клуба требует Vanguard (`anticheat.required` содержит `vanguard`, как в seed) и `blockOnViolation` не
  выключен, выпадают все игры с античитом: гейт агента проверяет `required ∪ {свой античит}` и откажет им тем же
  `antiCheatBlocked`. Нет `antiCheat`, поле `null` или опущено — не скрывается ничего. Хеш ETag получает `|noVanguard`
  (и `|required`, когда скрыты все игры с античитом) только для укороченного списка, так что ETag остальных ПК не
  меняется, а ПК без Vanguard не получит `304` на полный список.
  Агент перечитывает каталог на первом heartbeat после старта и при смене `catalogVersion`: после перезагрузки (когда `vgk`
  загрузился) игры возвращаются; если `vgk` выгрузят посреди работы, список обновится при следующем обновлении каталога, а
  до того запуск остановит проверка агента, как раньше. `GET /games/{id}` скрытую игру отдаёт (как скрытую владельцем).
- **Тесты:** `VanguardGamesTests` (скрыто при `vgk` нет / не загружен, видно при загруженном и без данных, ETag),
  `VanguardOptionalGamesTests` (политика без `vanguard` в `required` или без блокировки — скрыты только Vanguard-игры),
  `PcAdminTests.The_hall_and_health_carry_the_games_volume_of_the_last_heartbeat`; E2E кассы — строка «Игровой диск» в
  «Состояние ПК» и `hardware` в `GET /admin/pcs`.

### SHELL_CHANGES п. 24–39: перед установкой шелла в клуб (после «SHELL_CHANGES: игровой диск…»)

- **Зачем:** сверка club-shell `5191853` со стороны сервера клуба (club-contracts, ветка `shell-changes-2026-10-02`,
  `b2a9fd5`) перед установкой на 65 ПК: бездиск с чистым C:, гибрид с локальным админом `Club`, G: на iSCSI.
- **Сервер:** D-79 (ПК без постоянного диска, M0012, `adminUpdatePc {stateless}`); тесты —
  `RegisterProofTests.A_pc_without_persistent_storage_…`, `…In_audit_a_pc_without_persistent_storage_…`; E2E кассы —
  переключатель в «Зал и устройства» и `PATCH /admin/pcs/{id} {stateless}` у владельца (кассиру 403).
- **Агент:** п. 24 (чужой привилегированный аккаунт киоска не берётся, `kioskUser.problem` в heartbeat), п. 25
  (`paths.persistent`), п. 26 (`shell.kioskUser.folderRedirect`, очистка при сбросе профиля), п. 29 (LSA-секрет вместе с
  паролем, смена пароля после входа киоска, `passwordRotationDays`), п. 30 (HWID без iSCSI/USB-дисков), п. 35 (регистрация
  ждёт конца установки Windows) — docs/DISKLESS.md, docs/SHELL_REPLACEMENT.md.
- **Сервер, второй блок:** D-80 (своя политика ПК клуба, M0013, `GET/PUT/DELETE /admin/policy`; сид политики больше без
  `dnsServers`); тесты — `ClubPolicyTests`; E2E кассы — маршруты у владельца и кассира на mock и настоящем сервере,
  редактор «Политика ПК» в «Зал и устройства» на mock.
- **Агент и шелл, второй блок:** п. 27 (DNS по DHCP в политике по умолчанию), п. 28 и 33 (`sys.adminExit`: окно
  обслуживания администратора — шелл не перезапускается и это не падение, флешки работают; USBSTOR `Start=3` при удалении
  агента), п. 31 (Steam из `SteamPath` пользователя и `libraryRoots`, пересканирование по `scanIntervalSec` и при
  появлении диска, перепроверка `games.installStatus` в шелле), п. 34 (шаблоны без `\` — только по имени, дети игры и
  агента, подписанные файлы античитов; на время окна обслуживания список не действует) — docs/KIOSK_MODE.md,
  docs/GAME_LAUNCHERS.md, docs/SECURITY.md.
- **Установщик и релиз, третий блок:** п. 32 (MSI ставит `ClubDisklessHelper` только там, где его нет, никогда не
  заменяет, не останавливает и не удаляет его службу, не переподписывает exe; «read-only» в описаниях исправлено), п. 35
  (`prepare-image.ps1` удаляет `secure\kiosk.cred`, `cache\*.json`, `profile-*.marker`, `cache\profile-keep`, чистит
  `paths.persistent` и возвращает USBSTOR), п. 38 (агент и библиотеки — .NET 10 LTS, агент self-contained single-file,
  бандл без загрузки рантайма .NET), п. 39 (версия исходников 1.0.18; выпуск — пуш тега `v1.0.18`, `release.yml` даёт
  MSI, `ClubShellSetup.exe`, `SHA256SUMS.txt` и подписи, если заданы секреты подписи) — docs/DISKLESS.md, docs/UPDATES.md.

### Касса: время по сумме и исправление пополнения (после «SHELL_CHANGES п. 24–39»)

- **Зачем:** просьбы владельца «при открытии время нельзя по сумме открыть» и «возвраты с кассы (когда случайно
  неправильная сумма оплаты)». Решения — D-90, D-91 (§12.1); всё вне контракта — §12.2 п. 23. Без миграции, без нового
  агента и шелла.
- **Время по сумме** (D-90): необязательное `amount` (тийины, 1…100 000 000) у `POST /admin/quote`, `POST /admin/sessions`,
  `POST /admin/sessions/guest` и `POST /admin/sessions/extend` — только предоплата почасовым тарифом (`400 amount
  postpaid`, `400 amount package`). Сервер в транзакции действия берёт наибольшее целое число минут от самой короткой
  покупки (5 мин или `min_minutes` тарифа; у продления — 5) до 24 ч и `max_minutes` тарифа (у продления — минус уже
  купленное), чья цена той же функцией `Pricing.Compute` (процент дня, одна лучшая скидка) не больше `amount`
  (`Pricing.MostFor`, двоичный поиск: цена не убывает с минутами), и продаёт ровно их; присланные `minutes` (контракт их
  требует) не учитываются. Списывается цена этих минут — не больше суммы, остаток неполной минуты не продаётся. Меньше
  самой короткой покупки — `409 conflict amountTooLow {minutes, total}`. Гость по-прежнему платит ровно цену (D-48):
  `payment.amount` — цена из квоты, не набранная сумма (иначе `409 priceChanged {total}`). Квота с `amount` отвечает
  теми же полями (`minutes` — купленные минуты), у продления касса шлёт ещё `sessionId` (максимум тарифа). Касса:
  кнопка «По сумме» рядом с минутами в «Посадить» и «Продлить», поле суммы и строка «≈ 1 ч 46 мин · спишется …»;
  касса отправляет `amount` и минуты из квоты, оплата и баланс — как раньше.
- **Исправление пополнения** (D-91): `POST /admin/wallet/topup/cancel {transactionId, reasonCode: wrongAmount|wrongClient|
  other, note?, amount?}` (заметка 3–200 обязательна для `other`; `Idempotency-Key` обязателен, строгий; ключ API —
  `403 staffOnly`). Только простое пополнение на кассе (`404 transaction`; оплата посадки или продления, оплата долга,
  пополнение ключом API — `409 notCorrectable`), один раз (`409 alreadyCancelled`, кошелёк блокируется первым), только в
  смене, которая его приняла, пока она открыта (`409 topUpShiftClosed`, и владельцу). Кассир — только своё пополнение
  (`403 notOwnTopUp`) и в первые 15 минут (`403 cancelWindow {minutes: 15}`), с `limits.cashOutOwnerOnly` — без выдачи
  наличных (`403 ownerOnly`; исправление в бо́льшую сторону можно); владелец — любое пополнение кассы в открытой смене.
  Деньги должны быть на балансе: «можно потратить» (баланс за вычетом счёта открытой постоплаты, как у бара) не меньше
  суммы с её бонусом минус правильное пополнение, иначе `409 topUpSpent {spendable, required}` — частичной отмены нет.
  Наличные уходят из ящика под сильной блокировкой смены (`409 cashShort {available}`). С `amount` сначала проводится
  правильное пополнение тем же способом (свой бонус по ступеням или акции, журнал `topUp` с `meta.correctionOf`,
  `bigTopup`; автоматизация `topupAtLeast` — как у одного правильного пополнения, D-129), затем отмена. Проводки отмены —
  строка `topUp` на −сумму тем же `method` и строка `bonus` на −бонус (`meta {kind: topUpCancel, cancelOf, reasonCode}`,
  `ref` — отменяемое пополнение), поэтому все суммы по способам — X/Z, `expectedCash`, «Принято за смену», отчёты,
  наличные к выдаче гостю — сходятся сами; `lifetime_spent` не меняется. X/Z получают `topUpCancels`/`topUpCancelCount`,
  вебхук `shiftClosed` — «отменено пополнений N на M». Журнал `topUpCancel` (`amount`, `meta {method, bonus,
  transactionId, cancelOf, topUpAt, reasonCode, note, correctedTo, correctedId}`); `suspicious` — отмена от
  `notifications.bigTopupAt` и в момент, когда отмены кассира за смену достигают `control.earlyEndsPerShift`. Лента:
  вид `topUpCancel` (`paid` — отданные деньги способом, `drawer` −сумма для наличных), отменённое пополнение —
  `voided: true`. Контроль: `corrections` (записи `topUpCancel` периода) и у кассира `topUpCancels`/`topUpCancelled`.
  Ответ `200 {cancelled {id, at, transactionId, topUpAt, amount, bonus, method, reasonCode, note, staffName}, balance,
  topUp: {balance, transaction, bonus} | null, expectedCash}`. Касса: в ленте у пополнения «Исправить / отменить…» —
  «Исправить сумму» (правильная сумма) или «Отменить пополнение» (причина).

### 11.1 Все 75 required-операций + WS → срезы

| # | operationId | Метод и путь | Срез |
|---|---|---|---|
| 1 | register | POST /agents/register | S1 |
| 2 | refresh | POST /agents/refresh | S1 |
| 3 | heartbeat | POST /agents/{pcId}/heartbeat | S1 |
| 4 | sendTelemetry | POST /agents/{pcId}/telemetry | S1 |
| 5 | getConfig | GET /agents/{pcId}/config | S1 |
| 6 | getPolicies | GET /agents/{pcId}/policies | S1 |
| 7 | getCommands | GET /agents/{pcId}/commands | S1 |
| 8 | ackCommand | POST /agents/{pcId}/commands/{commandId}/ack | S1 |
| — | (AsyncAPI) | WS /ws/agent: все required-операции — `sendPing`/`receiveAgentPing`, 10 команд (§6.4), 7 событий (§6.3), push `walletUpdated`/`sessionUpdated`/`userRevoked` (§6.5) | S1: рукопожатие, ping/pong, очередь и ack, все 10 построителей команд, 7 событий; S2: push сеансов/кошелька; S4: `userRevoked`, `endSession`/`extendSession`; S4: триггеры кассы; S5: `refreshConfig`/`reloadPolicy` по bump версий |
| 9 | login | POST /auth/login | S2 |
| 10 | startQrLogin | POST /auth/qr/start | S2 |
| 11 | getQrLoginStatus | GET /auth/qr/{token} | S2 |
| 12 | guestLogin | POST /auth/guest | S2 |
| 13 | logout | POST /auth/logout | S2 |
| 14 | getUser | GET /users/{userId} | S2 |
| 15 | updateUser | PATCH /users/{userId} | S2 |
| 16 | getUserStats | GET /users/{userId}/stats | S2 |
| 17 | getUserAchievements | GET /users/{userId}/achievements | S2 |
| 18 | getUserLoyalty | GET /users/{userId}/loyalty | S2 |
| 19 | getCurrentSession | GET /sessions/current | S2 |
| 20 | createSession | POST /sessions | S2 |
| 21 | pauseSession | POST /sessions/{id}/pause | S2 |
| 22 | resumeSession | POST /sessions/{id}/resume | S2 |
| 23 | endSession | POST /sessions/{id}/end | S2 |
| 24 | extendSession | POST /sessions/{id}/extend | S2 |
| 25 | postSessionEvents | POST /sessions/{id}/events | S2 |
| 26 | getTariffs | GET /tariffs | S2 |
| 27 | getGames | GET /games | S3 |
| 28 | getGame | GET /games/{id} | S3 |
| 29 | sendLaunchReport | POST /games/{id}/launch-report | S3 |
| 30 | getUpdateManifest | GET /updates/{channel}/manifest | S3 |
| 31 | getPc | GET /pcs/{pcId} | S3 |
| 32 | adminLogin | POST /admin/login | S4 |
| 33 | adminLogout | POST /admin/logout | S4 |
| 34 | adminMe | GET /admin/me | S4 |
| 35 | adminOverview | GET /admin/overview | S4 |
| 36 | adminOpenSession | POST /admin/sessions | S4 |
| 37 | adminExtend | POST /admin/sessions/extend | S4 |
| 38 | adminEnd | POST /admin/sessions/end | S4 |
| 39 | adminTopUp | POST /admin/wallet/topup | S4 |
| 40 | adminCommand | POST /admin/pcs/{pcId}/command | S4 |
| 41 | adminShift | GET /admin/shift | S4 |
| 42 | adminOpenShift | POST /admin/shift/open | S4 |
| 43 | adminCloseShift | POST /admin/shift/close | S4 |
| 44 | adminQuote | POST /admin/quote | S4 |
| 45 | adminPcs | GET /admin/pcs | S4 |
| 46 | adminAddPc | POST /admin/pcs | S4 |
| 47 | adminUpdatePc | PATCH /admin/pcs/{pcId} | S4 |
| 48 | adminDeletePc | DELETE /admin/pcs/{pcId} | S4 |
| 49 | adminStaff | GET /admin/staff | S5 |
| 50 | adminAddStaff | POST /admin/staff | S5 |
| 51 | adminUpdateStaff | PATCH /admin/staff/{id} | S5 |
| 52 | adminClients | GET /admin/clients | S5 |
| 53 | adminAddClient | POST /admin/clients | S5 |
| 54 | adminUpdateClient | PATCH /admin/clients/{id} | S5 |
| 55 | adminBindClientCard | POST /admin/clients/{id}/card | S5 |
| 56 | adminSetClientPassword | POST /admin/clients/{id}/password | S5 |
| 57 | adminClientTransactions | GET /admin/clients/{id}/transactions | S5 |
| 58 | adminRedeemPromo | POST /admin/promo/redeem | S5 |
| 59 | adminSettings | GET /admin/club | S5 |
| 60 | adminSaveSettings | PATCH /admin/club | S5 |
| 61 | adminApiKey | GET /admin/club/api-key | S5 |
| 62 | adminRotateApiKey | POST /admin/club/api-key | S5 |
| 63 | adminTariffs | GET /admin/tariffs | S5 |
| 64 | adminAddTariff | POST /admin/tariffs | S5 |
| 65 | adminSaveTariff | PUT /admin/tariffs/{id} | S5 |
| 66 | adminDeleteTariff | DELETE /admin/tariffs/{id} | S5 |
| 67 | adminProducts | GET /admin/products | S5 |
| 68 | adminUpdateProduct | PATCH /admin/products/{id} | S5 |
| 69 | adminReceiveProduct | POST /admin/products/{id}/receive | S5 |
| 70 | adminGames | GET /admin/games | S5 |
| 71 | adminHealth | GET /admin/health | S5 |
| 72 | adminUpdateTicket | PATCH /admin/health/tickets/{id} | S5 |
| 73 | adminSaveHealthSettings | PATCH /admin/health/settings | S5 |
| 74 | adminControl | GET /admin/control | S5 |
| 75 | adminReports | GET /admin/reports | S5 |

Итог: S1 — 8 и WS, S2 — 18, S3 — 5, S4 — 17, S5 — 27 (8+18+5+17+27 = 75). Остальные 27 операций контракта, включая
`adminTestNotification`, отвечают 501 с S0; `getBalance` (S2) и `reportAntiCheat` (S3) затем реализуются сверх
контракта, так что после S3 501 отвечают 25. Вне контракта: balance, game-settings (list, DELETE) — S2;
anticheat/report — S3; `PATCH /admin/games/{id}` (реализуется) и `/admin/network*` (501) — S5.

---

## 12. Решения по умолчанию и вопросы владельцу

### 12.1 Решения по умолчанию (приняты, работа идёт; владелец может отменить)

| ID | Решение |
|---|---|
| D-1 | Сервер живёт в монорепо `server/`, net10, отдельный sln и CI-job на ubuntu + PG18; агент остаётся на net8 (до SHELL_CHANGES 38: с 2026-10-25 агент тоже net10, self-contained) |
| D-2 | DTO агента и игрока — из ClubShell.Contracts (новые добавляются туда же); admin DTO пишутся вручную; сериализация — `JsonDefaults` / `AdminJson` (§2.4) |
| D-3 | Контракт вендорится в `server/contracts` с `REF`; CI проверяет дрейф |
| D-4 | Повтор подписи **не** отклоняется (`ReplayMode=Log`); режим `Reject` → `409 replay` только для POST/PATCH без ключа |
| D-5 | Подпись обязательна для режимов agent и user; режима «только лог» нет |
| D-6 | `X-Club-Key` (enrollment) ≠ `ck_` (owner API key); обе ротации с grace только у enrollment |
| D-7 | Регистрация строгая: неизвестный HWID → pendingApproval, одобрение через `PATCH maintenance:false`; `AutoApprovePcs` только для dev и тестов |
| D-8 | Цена — одна функция для всех каналов; возврат пропорционален оплаченному; soft delete тарифов и снимок цены в сеансе |
| D-9 | Бонусы идут на основной баланс (`type=bonus`), `bonus_balance=0` — заменено D-106 (отдельный бонусный счёт) |
| D-10 | Постоплата останавливается на границе минуты, когда следующая минута не по средствам (баланс + `PostpaidCreditLimit` = 0); не хватает на первую минуту — `402` |
| D-11 | Офлайн-реплей принимается по одному токену агента при выполнении условий §5.11, с overdraft |
| D-12 | Блокировка не останавливает оплату; grace 60 с бесплатно; сервер не завершает сеансы офлайн-ПК раньше 240 мин |
| D-13 | ~~`features.callAdmin=false`, как и shop/chat/booking/tournaments/topup/apps: у кассы нет окна тикетов; события `callAdmin` из телеметрии сохраняются~~ Заменено D-62 (касса, часть 3) |
| D-14 | Каталог игр, товары и политика берутся из seed-JSON в `data/` (upsert по id при старте, bump версий): в контракте нет CRUD игр и товаров |
| D-15 | Один промокод — один раз на клиента |
| D-16 | Зона времени клуба `Asia/Tashkent` из конфига; вся календарная логика в местном времени |
| D-17 | TTL токена игрока 12 ч; неудачный вход считается по имени; один повтор `X-Trace-Id` (refresh агента) бесплатный, следующие считаются |
| D-18 | QR: `start` и `status` реализованы, но без маршрута подтверждения статус всегда `pending`→`expired`; вкладку QR прячем флагом, когда он появится в контракте |
| D-19 | Одна сеть, один клуб на развёртывание, `club_id` везде; `/admin/network` → 501 |
| D-20 | Один инстанс (advisory lock `CSHub`); масштабирование — позже, через LISTEN/NOTIFY |
| D-21 | Сброс пароля клиента кассиром отзывает его токены (`userRevoked`) |
| D-22 | Правила: скидки не суммируются (берётся максимум); комендантский час и blacklist проверяются во всех каналах |
| D-23 | Прод на Railway, регион EU West: один сервис с volume `/app/data`, 1 реплика, Railway Postgres, IP клиента из `X-Real-IP`, MSI вне сервера (§S6). Почему EU West: ближе к Узбекистану у Railway региона нет. Почему облако: клубу не нужен свой сервер, владелец и касса работают откуда угодно, а общая сеть клубов (D-19, пока 501) ляжет туда же. Когда пропадает интернет клуба, ПК работают офлайн (§5.11), но кассир не может открыть новые сеансы. Локализация ПДн: с 27.03.2026 ст. 27¹ закона РУз «О персональных данных» разрешает хранение за рубежом при соблюдении условий. Строго локальными остались биометрия, генетические данные и данные абонентов связи; ClubShell их не хранит. Условия надзора уточнить у юриста |
| D-24 | Гость с улицы — временная учётка (`role='guest'`, `transient`), её создаёт новый маршрут `POST /admin/sessions/guest` вместе с сеансом в одной транзакции; кода входа нет. Отдельный маршрут, а не необязательный `userId`: §9 контракта разрешает делать обязательное поле необязательным только в `/api/v2` |
| D-25 | «Гость» на ПК входит в открытый сеанс, только если его открыла касса для временного гостя (`origin='cashier'`, `created_by_staff_id`, `transient`); работает и при `Club:GuestLogin=false`. С D-96 — только с кодом места |
| D-26 | Любой вход (пароль, карта, «Гость») на ПК с открытым сеансом другого игрока — `403 pcOccupied`; «Гость» проверяет это до создания учётки |
| D-27 | Вход, открытие и завершение сеанса кассой на одном ПК сериализуются транзакционной advisory-блокировкой ПК (`AdvisoryLocks.PcAsync`); тик, выводящий временного гостя, берёт её без ожидания |
| D-28 | Завершение кассой выводит игрока с ПК при любой роли (токен удаляется, `userRevoked sessionEnded` после `endSession`); тик — только временного гостя, когда время вышло или кончился лимит; клиент с кончившейся предоплатой остаётся входом (автостарт) |
| D-29 | Открытие кассой удаляет токен другого игрока на ПК и шлёт `userRevoked seatTaken` до push сеанса |
| D-30 | Постоплата с кассы для клиентов и гостей: необязательное `prepaid` (по умолчанию `true`); `minutes` остаётся обязательным и для постоплаты/пакета игнорируется |
| D-31 | Долг клиента на постоплате ограничен `limits.memberDebtLimit` (тийины; нет или ≤ 0 — `Sessions:PostpaidCreditLimit` = 0, без долга); у гостей 0 по-прежнему значит «без лимита», поэтому в консоли это переключатель плюс сумма |
| D-32 | Открытие постоплаты блокирует открытую смену `FOR SHARE` последней (нет — `409 shiftClosed`) и пишет её id в журнал; открыть любой сеанс без смены нельзя, завершить — можно |
| D-33 | Счёт постоплаты берут после завершения отдельным листом карты (`settleDebt`) или выдают гостю возврат; неоплаченное ждёт в «Расчёт с гостями и долги», закрытие смены только предупреждает |
| D-34 | `settleDebt`: ровно `−balance` в тийинах (`409 debtChanged {debt}`, `409 noDebt`), без бонуса, `bigTopup` и `topupAtLeast`; в журнале `topUp` с `meta.debt` |
| D-35 | Бонус по порогам — только с суммы сверх долга: `Bonus(max(0, amount − debt))`, долг читается под блокировкой кошелька |
| D-36 | Временный гость бонусных денег не получает: ни по порогам, ни от правила `bonus` (правило срабатывает, сообщения и прочее идут) |
| D-37 | Выдача гостю наличными, безопасное умолчание: `payable = max(0, min(balance, Σ refund − Σ выдач, Σ наличных topUp − Σ выдач))`, сумма ровно `payable`; только временный гость без открытого сеанса, в открытой смене, ящик должен вмещать (`409 cashShort`); строка `adjustment`, `method='cash'`; клиентам выдач нет |
| D-38 | Пакеты — только предоплата (`400 prepaid/package`, кроме офлайн-реплея); `adminQuote` отдаёт `rule` и `minutes` |
| D-39 | Продление пакетного сеанса: «Ещё пакет» (тот же тариф, сервер ставит минуты пакета) или почасовой тариф зоны (явный `tariffId`) |
| D-40 | Внесение и изъятие — отдельная append-only таблица `cash_movements` с кодом причины (`change\|collection\|expenses\|other`) и заметкой; изъятие — смена `FOR NO KEY UPDATE`, не больше ящика; `limits.cashOutOwnerOnly`; ключ API — `403 staffOnly`; крупное изъятие — `suspicious` |
| D-41 | `expectedCash = opening + (наличные пополнения сотрудников) + cashIn − cashOut − payouts`; наличные ключа API (`apiCash`) в ящик не считаются; считает только сервер |
| D-42 | Смена хранит, кто её закрыл (`closed_by_staff_id`, `closed_by_name`) |
| D-43 | Лента операций — журнал смены (`audit_entries_shift`); оплаченное открытие — одна строка, его `topUp` помечен `forSession` и в ленте скрыт; кассир видит открытую и последнюю закрытую смену, владелец — любую; «сегодня» — местный день клуба |
| D-44 | Действия журнала `cashIn`, `cashOut`, `payout` пока вне перечня контракта: `adminControl` их не показывает (§12.2 п. 15) |
| D-45 | Лента в консоли — третьей колонкой только от 1800 CSS px, ниже — в пустом состоянии правой панели |
| D-46 | Новые POST (`/admin/sessions/guest`, `/admin/shift/cash`, `/admin/wallet/payout`) без `Idempotency-Key` — `400`; консоль держит ключ на всё действие до определённого ответа |
| D-47 | Порядок блокировок записан как есть (§4.4): идемпотентность → блокировка ПК → sessions → wallets → shifts → pcs/вставка сеанса → user_tokens; после сильной блокировки смены ничего не берётся |
| D-48 | Предоплата гостя и его продление — ровно цена в момент операции (`409 priceChanged {total}`); клиент может заплатить больше, как раньше |
| D-49 | `seats[].signedIn`: игрок сеанса держит живой токен этого ПК («ждёт входа» — часы уже идут) |
| D-50 | Возврат за неиспользованное время — только при завершении кассой (admin/error); «Выйти» гостя оставляет время неиспользованным (вопрос владельцу) |
| D-51 | Чеки и отчёты печатает браузер (#print-root, `@page` по высоте, настройки бумаги на консоль); «Не является фискальным чеком»; сервер не участвует |
| D-52 | Бар — один маршрут `POST /admin/shop/sales` (только сотрудник, открытая смена, ключ обязателен, строго). Продажа способом (`payment`, сумма = итог) — только `shop_sales` и строки, кошелёк не трогается, `userId` лишь называет покупателя; продажа с баланса — строка `purchase` на −total и `shop_sales` с `method='balance'`. Пополнения вместе с покупкой нет. `saleId` кассы — первичный ключ: повтор под новым ключом — `409 saleExists {sale}` |
| D-53 | Товары — по цене прайса (без скидок, без правки цены на кассе); итог кассы ≠ серверу — `409 priceChanged {total, prices}`, ничего не проведено; одна оплата ≤ 100 000 000 тийин |
| D-54 | Склад — условный `UPDATE` на строку по id товара (`stock_qty − q`, неотслеживаемые остаются NULL), 0 строк — `409 outOfStock {productId, available}` (0, если не в продаже), `time` — `409 notSellable`; продажа никогда не пишет `in_stock`; `lowStock` при пересечении порога; правка товара шлёт только изменённые ключи, `stockQty` — с `expectedStockQty` (`409 stockChanged {stockQty}`) |
| D-55 | С баланса — никогда в долг; при открытой постоплате доступно баланс − max(0, `Frozen(снимок, used+60 с)` − `charged_total`) (чтение без блокировки), иначе `402 insufficientFunds {required, available}`; временный гость может тратить остаток, его сумма к выдаче уменьшается, аннулирование её возвращает |
| D-56 | Аннулирование — только целиком, с причиной (`mistake\|returned\|defect\|other`, заметка 3–200 для `other`); кассир — 15 минут (`403 voidWindow {minutes}`), владелец — всегда; способом — только в своей смене (`409 saleShiftClosed`), наличные — не больше ящика (`409 cashShort`); с баланса — в любой открытой смене строкой `purchase` на +total (не `refund`); `defect` на склад не возвращает; одно на продажу (`409 alreadyVoided`); `suspicious` — от `bigTopupAt` и при достижении `earlyEndsPerShift` аннулирований кассира за смену |
| D-57 | X/Z: `shop` = −Σ `purchase` + продажи способами − их аннулирования; `shopByMethod {cash, card, payme, click, uzum, balance}`, `shopVoids`, `shopVoidCount`; `expectedCash` += `shopByMethod.cash`; «Сегодня»: `shopByMethod` (способы), `taken` с деньгами бара, `byMethod` — только пополнения, `shop` — все товары; отчёты: `shop` с продажами способами, `topProducts` из строк неаннулированных продаж; старый Z — нули |
| D-58 | Владелец заводит товар на кассе (`POST /admin/products`, `source='desk'`) и убирает в архив (`DELETE`, `deleted_by='desk'`); seed удаляет только свои товары и возвращает только удалённые им самим; кассиру переключатель «В наличии» не показывается |
| D-59 | Пересадка — `POST /admin/sessions/move {fromPcId (обязателен), sessionId?, toPcId, tariffId?}`: блокировки обоих ПК по возрастанию id, перенаправление `sessions.pc_id`, без строк леджера, часы идут; `locked` → `active`, `paused` возобновляется (`402` для постоплаты без средств), `ending` — `409`; цель — живая, на связи, не на обслуживании, свободная, без неизвестного серверу сеанса агента (`409 targetHasLocalSession`) |
| D-60 | Тариф при пересадке: предоплата оставляет свой, если он действует в зоне цели, иначе нужен почасовой тариф зоны (`409 tariffZone {zone}` без него, `403 tariffZone` с неподходящим) — только для будущих продлений, без пересчёта и возврата; постоплата — всегда своя замороженная цена (`400 tariffId postpaid`) |
| D-61 | Старый ПК после пересадки: push «вида завершения» и `userRevoked seatMoved`; его `/end` — `409 sessionNotActive` с этим видом, его `/events` — `204` и только запись (`applied=false`); `/pause`, `/resume`, `/extend` — `401 userToken` (токен удалён); «Гость» на новом ПК входит в пересаженный сеанс временного гостя (с D-96 — по новому коду из ответа пересадки); завершение кассой перепроверяет ПК (`409 sessionMoved`) |
| D-62 | `callAdmin` реализован (`201 {ticketId, createdAt, queuePosition}`, единственный 4xx — `403 pcMismatch`), `admin_calls UNIQUE(pc_id, at)` сводит вызов и его копию из телеметрии; копии из телеметрии и «[user report]» — с проверкой и под точкой сохранения; вызов из телеметрии старше 30 мин — закрыт; повтор за 10 мин после «Иду», пока вызов не закрыт, — `acked` с `repeat` и временем того «Иду» (повторы окно не продлевают); отчётов о проблеме — не больше 5 на ПК в час; `features.callAdmin` — выбор владельца, по умолчанию включён; M0009 один раз включает сохранённый `false`. Заменяет D-13 и отвечает на Q-6 |
| D-63 | Окно вызовов: `overview.calls` — открытые и принятые за 12 ч; «Иду» (`ack`) принимает этот и более ранние открытые вызовы ПК и шлёт подключённому ПК `message` «Администратор идёт к вам» на 2 минуты (иначе `notified=false`; уже принятый или закрытый вызов — `notified=null`, ничего не отправлено); «Закрыть» (`resolve`); без ответа 12 ч — закрывает обслуживание, через 30 д — удаляет |
| D-64 | Звук в кассе — Web Audio каждые 5 с, пока есть открытый не повторный вызов; разблокировка кликом входа по PIN; громкость и «без звука» — на консоль (сервер не участвует) |
| D-65 | Массовые команды — `POST /admin/pcs/commands` (ключ обязателен, строго): точка сохранения на ПК, свой результат каждому; офлайн пропускается для `lock`/`reboot`/`shutdown`; занятый — для `reboot`/`shutdown` без `includeBusy`, с ним сеанс сначала завершается как «Завершить» (с `sessionIds` — только сеансы, показанные в подтверждении); запись `pcCommand {kind, batchId}`; повтор ключа — сохранённые результаты до ack |
| D-66 | Выбор на карте (Ctrl/Shift/«Выбрать»), панель «Выбрано N», подтверждения со списком игроков — касса (сервер не участвует) |
| D-67 | Раздел «Бар» кассы: сетка товаров, корзина, покупатель «Гость/Клиент», PayBox на продажу, снимок корзины на время неизвестного ответа — касса (сервер не участвует) |
| D-68 | Новые действия журнала `shopSale`, `shopVoid`, `sessionMove`, `callAck`, `callResolve`, `stockCreate`, `stockArchive` — вне `AdminAuditAction`, пока контракт их не перечислит (`adminControl` их не показывает); новые виды ленты `shopSale`, `shopVoid`, `sessionMove`; массовое завершение пишет обычный `sessionEnd` |
| D-69 | Порядок блокировок (§4.4) расширен: идемпотентность → advisory-блокировки ПК (пересадка — обоих, массовая с `includeBusy` — занятых, по возрастанию id, до любых строк) → `shop_sales` (аннулируемая продажа) → `sessions` → `wallets` → `products` (по id) → `shifts` (сильная — последней) → `pcs KEY SHARE` / вставка сеанса → `user_tokens` |
| D-70 | Строгая идемпотентность для продажи, аннулирования, пересадки и массовых команд: известный ключ с другим телом — `409 idempotencyKeyReused`; остальные маршруты — как раньше (только лог) |
| D-71 | `seats[].game` в `GET /admin/overview` — из heartbeat агента (`runningGames`, самая поздняя по `startedAt`), привязка к сеансу по `currentSessionId` (без сравнения часов ПК и сервера); только занятый или заблокированный ПК; игра из каталога клуба (снятая с каталога во время игры ещё показывается); `launch_reports` не используется (без отчёта о выходе игра «зависла» бы до конца сеанса) |
| D-72 | Ошибки сервера — в Sentry (`Sentry.AspNetCore`, `ErrorReporting.cs`), только если задан `Sentry:Dsn` (`Sentry__Dsn`) или `SENTRY_DSN` и SDK примет его и значения `Sentry:*`: Sentry 6 бросает исключение внутри `builder.Build()` и без DSN, и на опечатку в DSN или недопустимое значение (`SampleRate=0`, `TracesSampleRate=100`) — сервер не стартовал бы; вместо этого Sentry выключается с одной строкой в stderr без DSN. Событие — каждый лог `Error`/`Critical` и `Warning` этого сервера с исключением (упавшие проходы воркеров); фреймворк и библиотеки — только от `Error` (их информационные логи несут URL с query); оборванный клиентом запрос — не ошибка. Повторы: одно событие одного вида в час (логгер, шаблон, тип исключения, место в коде сервера, SQLSTATE), следующее несёт `repeatsDropped` — упавшая база или воркер раз в секунду иначе съедят месячную квоту бесплатного плана (5 000) за полчаса. Наружу не уходит: заголовки, кроме `Accept`, `Content-Length`, `Content-Type`, `Idempotency-Key`, `User-Agent`, `X-Trace-Id`; query (`?token=` сокета агента, поиск клиента); тело; cookies; IP; пользователь; Sentry Logs (`SendDefaultPii`, тело и `EnableLogs` задаются кодом после конфигурации); логи `StaffTokens` и `PlatformLog` (PIN). Трассировка: 2 % чтений и 20 % записей кассы и игрока, ноль для `/health`, `/ws/agent` и `/api/v1/agents`. Релиз — `clubshell-server@<RAILWAY_GIT_COMMIT_SHA[..12]>` |
| D-73 | Игровой диск и железо в кассе: `gamesVolume` из последнего heartbeat в `GET /admin/pcs` и `GET /admin/health` — сырой объект агента (null-поля опущены, `null` — не присылал), касса решает, что показать (выключенный ПК и `owner: none` — ничего); железо — `pcs.hardware` как есть. В `GET /admin/overview` не добавлено: карта зала их не показывает |
| D-74 | `GET /games` скрывает игры, которые ПК без Vanguard не запустит, пока последний heartbeat ПК говорит `vanguardInstalled = false` или `vanguardLoaded = false`: с эффективным античитом Vanguard (`vanguard` или Riot без тега — как агент), а если политика клуба требует `vanguard` в `anticheat.required` при включённом `blockOnViolation` (seed так больше не делает, Q-16) — все игры с античитом, как откажет гейт агента; без `antiCheat` или с `null` — ничего; Secure Boot и TPM не учитываются (их проверяет агент при запуске); ETag укороченного списка свой, у полного — прежний; `GET /games/{id}` не скрывает |
| D-75 | Неверные карты при входе считаются по ПК (`card:<pcId>` в `login_failures`, те же 5 за 15 мин и повтор trace-id, что у пароля): 5 — `401 badCredentials attemptsLeft=0` до конца окна, даже для привязанной карты; верная карта счётчик не сбрасывает; другие ПК и пароль не затронуты. Киоск при `attemptsLeft=0` пишет «Слишком много попыток» |
| D-76 | Неверные PIN кассы считаются в базе (`staff_login_failures`, M0010) по клубу и источнику, под `pg_advisory_xact_lock` клуба (те же проверки идут и до блокировки, чтобы поток отказов не стоял в очереди; ожидание не дольше 5 с). Источник — браузер, которому клуб доверяет: касса шлёт с PIN `deviceId` (32 случайных байта в localStorage, переживает выход), доверие даёт верный PIN с ним за последние `PinDeviceTrustDays` = 60 дней (`staff_devices`, только SHA-256); иначе IP (IPv6 — /64, не IPv4 /24: клуб и мобильные сети за одним NAT). Лимиты: 5 за 900 с на источник (`scope=source`); 30 за 24 ч со всех недоверенных источников клуба (`scope=club`: игрок в Wi-Fi клуба или перебор с сотни адресов закрывают только новые браузеры, кассы входят); 30 за 24 ч со всех доверенных (`scope=trusted`: кассир не обойдёт лимит новыми браузерами). Отказ — `429 rateLimited {retryAfterSec, scope}` + `Retry-After`, и для верного PIN; отказ не записывается; верный PIN счётчик не сбрасывает (как D-75); `400 clubCode required` не считается; неизвестный код и выключенный клуб — неудача в корзине `Guid.Empty`, только лимит источника. Первое срабатывание клубного лимита за окно — вебхук `suspicious` и `LogError` (Sentry: id клуба и счётчики). Перезапуск и деплой счёт не сбрасывают, старое чистит `MaintenanceWorker`; выданные токены лимит не трогает. Доверие снимается, когда сотрудника, входившего в браузере последним, отключают или ему меняют PIN (и при сбросе PIN платформой): иначе уволенный кассир или вор PIN перебирал бы в лимите касс и мог закрыть их; общая касса снова доверенная после следующего верного входа. 30 неверных PIN с доверенных браузеров за 24 ч закрывают вход всем доверенным браузерам клуба, кассам тоже; новый браузер при этом входит, пока не исчерпан лимит новых. Касса пишет, сколько ждать, а при `scope=club` — что войти можно с компьютера, где уже входили. Закрывает Q-10 |
| D-77 | PIN первого владельца не попадает в лог: при пустой `staff` и пустом `Club:OwnerPin` случайный 6-значный PIN пишется в `Auth:OwnerPinPath` (`data/owner-pin.txt` на volume, 0600, через временный файл и переименование) до создания владельца, в лог — только путь; без пути или при ошибке записи старт падает и владелец не создаётся (на volume уже лежит pepper, с которым дамп базы открывает любой PIN, так что файл новой границы не добавляет). `Club:OwnerPin` проверяется как PIN сотрудника (4–8 цифр): неверный роняет старт, сообщение называет настройку, но не значение. Каждый старт со `staff` напоминает без PIN: сгенерированный PIN ещё действует (файл удаляется, как только нет), `Club:OwnerPin` ещё равен PIN активного владельца (сменить в кассе, затем удалить переменную) или не используется (удалить). Новый PIN в `adminUpdateStaff` отзывает остальные токены сотрудника, кроме токена запроса: владелец, сменивший свой PIN, остаётся в этой сессии, кассир со сменённым PIN выходит везде. Вход со старым PIN, идущий одновременно со сменой, токена не сохраняет: вход читает строку сотрудника `FOR SHARE`, смена ждёт его и отзывает и этот токен (или вход ждёт смену и видит новый PIN); то же для сброса PIN платформой. Ключ API смена PIN не отзывает (владелец читает `ck_` в кассе): если мог утечь PIN владельца, после смены PIN смените и ключ (`adminRotateApiKey`). CI `docker-smoke` читает PIN из volume и проверяет, что лог называет только файл |
| D-78 | Ключ клуба и HWID только называют ПК: перерегистрация одобренного ПК, которому выдан секрет, доказывается подписью текущим `signingSecret` (§3.2, §3.3), и с доказательством секрет сохраняется. `Agents:RegisterProof`: `audit` (по умолчанию) — без доказательства как раньше плюс Warning; `enforce` — без доказательства ничего не пишется и ответ `403 pendingApproval`, кроме окна владельца (`maintenance:true` → `pcs.reenroll_until`, `Agents:ReenrollWindowMin` = 60 мин, только офлайн-ПК, закрывается новыми данными, `maintenance:false` и закрытым тикетом здоровья, вернувшим ПК в работу); `off` — как до D-78. Агент 1.0.18: при старте refresh, регистрация только при отвергнутом refresh (не при сетевой ошибке) и подписанная сохранённым секретом, `X-Server-Time` ответов refresh задаёт его часы; HWID в журнале — 8 первых символов, логины игровых аккаунтов в журнал не пишутся (журнал читает игрок). `enforce` — когда все одобренные ПК на 1.0.18+ и в логе N дней нет Warning «without a valid proof»; ПК со старым агентом при `enforce` после каждого включения ждал бы окна владельца |
| D-79 | ПК без постоянного диска (SHELL_CHANGES 25): бездисковое место грузит чистый C: и при каждой загрузке теряет секрет подписи. Владелец отмечает ПК (`adminUpdatePc {stateless}`, `pcs.stateless`, M0012; касса — «Без постоянного диска» в «Зал и устройства»); перерегистрация такого ПК без доказательства — `ProofOutcome.Stateless`: новые данные, в логе Information, а не Warning D-78; при `enforce` — только пока ПК офлайн (как окно владельца), обслуживание не включается. Без отметки — как D-78. Агент с этой сверкой может хранить личность, секреты, outbox и подтверждения питания в `paths.persistent`, если у места есть переживающий перезагрузку каталог; тогда отметка не нужна |
| D-80 | Своя политика ПК клуба (SHELL_CHANGES 27): владелец читает и заменяет документ `Policy`, который получают агенты (`GET/PUT /admin/policy`, вне контракта; `version` и `updatedAt` ставит сервер, тело проверяется схемой `Policy`), — клуб получает `policy_custom` (M0013), и сид при старте (D-14) его больше не перезаписывает; `DELETE /admin/policy` возвращает сид и снимает отметку. Любая смена — `policy_version + 1` и `reloadPolicy` подключённым ПК, остальные узнают версию из heartbeat. Касса — «Политика ПК» (JSON) в «Зал и устройства», кассиру 403. Сид (`config/policies.example.json`) больше не задаёт `dnsServers`: DNS остаётся от DHCP клуба |
| D-81 | Зал как в жизни (SHELL_CHANGES 94): у ПК есть `pcs.rotation` (0/90/180/270 — куда смотрит монитор), у клуба — план зала `clubs.hall_plan` (размер сетки, предметы `wall`/`bar`/`entrance`/`aisle`/`label`, области зон), M0021; текущие `x`/`y` не трогаются. Два ПК в одну клетку не встают: `PATCH /admin/pcs/{id}` и `POST /admin/pcs` на занятую клетку — `409 conflict {reason: cellTaken, pcId, x, y}`; перенос группы — одним `PATCH /admin/pcs/layout {items:[{id,x,y,rotation?}]}` (вне контракта, владелец; пакет проверяется целиком: обмен местами внутри пакета можно, клетку ПК вне пакета нельзя; журнал `pcLayout`). Места ставятся под блокировкой строки клуба, как регистрация; новый ПК без места (`POST /admin/pcs` без `x`/`y`, регистрация нового агента) — в первую свободную клетку построчно в ширину плана (иначе самый широкий занятый ряд, не меньше 10), ПК, занимающий место по MAC, — на клетку этого места. План — `PUT`/`DELETE /admin/pcs/plan` (владелец), отдаётся как `plan` в `GET /admin/pcs` и `hallPlan` в `GET /admin/overview`; места в обзоре — `seats[].place {x, y, rotation}`. Касса: «Карта» по умолчанию — план зала (весь зал в панели, «+»/«−»/«Весь зал», компактные плитки в мелком масштабе), «По зонам» — прежний вид; «Зал и устройства» — перетаскивание, выбор рамкой и Shift/Ctrl, «Расставить», поворот, предметы и области зон. ПК, уже стоящие в одной клетке, редактор показывает и предлагает развести |
| D-82 | Включение ПК с кассы: `POST /admin/pcs/commands {kind: wake}` — пакет Wake-on-LAN через включённый ПК клуба той же сети /24 (`via` в результате); `skipped online \| noMac \| noRelay`. Касса: «Включить» в карточке выключенного ПК; в панели «Выбрано N» — «Включить», «Открыть постоплату» (гостевая постоплата на свободных, по тарифу зоны, каждый ПК — свой запрос `POST /admin/sessions/guest`) и «Завершить сеансы» (`POST /admin/sessions/end` по каждому, долги — в «Расчёт с гостями и долги»); быстрый выбор «Все / Свободные / Выключенные / С сеансом» |
| D-83 | Касса считает деньги за смену, а не за сутки: `today` в `GET /admin/shift/operations` — с `opened_at` открытой смены (без открытой смены — нули, `from` = сейчас; `date` — по-прежнему местный день клуба). Плитка кассы — «Принято за смену», после закрытия смены она с нуля, как и «В кассе» |
| D-84 | Акция на пополнение «x2» (вне контракта): `settings.topUpPromo {enabled, bonusPct 1..400 (100 = x2), minAmount, days 0..6 (пусто — каждый день), from/to HH:mm (оба null — весь день; to < from — через полночь), until}` в `GET/PATCH /admin/club` (проверка — `400 validation topUpPromo.*`). Пополнение на кассе получает больший из бонусов: по ступеням или акции; строка бонуса — «Бонус за пополнение: акция +N%», в журнале `meta.promoPct`. Касса: пункт «Бонусы и акции» в «Настройка клуба» (вкладка «Бонусы, x2 и промокоды» страницы «Тарифы и цены») |
| D-85 | Карта кассы: левый клик только выбирает ПК (Shift/Ctrl — набор), правый — меню всех действий у курсора: занятый — «Продлить», «Пополнить», «Пересадить», «Бар», «Управление ПК» (сообщение, блокировка, перезагрузка, питание), «Открыть карточку», «Завершить сеанс»; свободный — «Включить ПК» (выключенный), «Посадить клиента», «Посадить гостя · предоплата / постоплата», «Управление ПК». Шаг с формой открывается окном над картой (та же карточка места), а не в правой колонке; правый клик по ПК из набора — окно действий с набором. Сервер не меняется |
| D-86 | Настройки и избранное — в аккаунте игрока, а не на ПК: `GET /users/{userId}/prefs` → `UserPrefs {theme?, locale?, volume?, muted?, uiSounds?, showMetricsOverlay?, favorites: string[]}` и `PUT` того же вида (вне контракта, `OwnedByPlayer`; `PUT` заменяет документ целиком, неуказанное поле — «не выбрано», на ПК действует значение клуба). Хранится в `users.prefs jsonb NOT NULL DEFAULT '{}'` (M0022). Проверки (`UserPrefs.Check`, общие с агентом): тема — имя файла до 64 символов без `\ / : * ? " < > \|`, `locale` — ru/uz/en, `volume` 0–100, `favorites` — не больше 60 разных id (`game:<id>`, `app:<id>`) до 64 символов из `A–Z a–z 0–9 . _ : -`; иначе `400 validation {field, reason}`. У гостя аккаунта нет: `403 guest` на оба. Агент при входе участника накладывает их поверх `shell.json` (запись в файл не идёт), сохраняет каждое изменение игрока на сервер и при выходе возвращает настройки клуба; Shell узнаёт об этом событием `settings.changed` |
| D-87 | Заставка на свободных ПК (вне контракта): `settings.screensaver {enabled, afterMinutes 1..120, items[≤20] {url http(s), type image\|video, durationSec 3..600}}` в `GET/PATCH /admin/club` (`400 validation screensaver.*`), смена — новая версия конфигурации и `refreshConfig`. ПК получает её как `shell.club.screensaver {enabled, afterSec, items}` (`ShellScreensaver` в C#/Rust/TS; пока владелец не сохранял — поля нет, и шелл ведёт себя как раньше). Шелл: на экране входа без игрока после `afterSec` без ввода — экран заставки с картинками и роликами владельца (без них — встроенные слайды с ценами), касание — снова вход; выключенная заставка не запускается; пока ПК свободен, шелл раз в минуту перечитывает настройки. Касса: «Экран игрока» → «Заставка на свободных ПК» |
| D-88 | Промокод игрока (вне контракта): `POST /wallet/{userId}/promo {code}` от агента с токеном игрока (тот же маршрут — для будущего мобильного приложения клуба) → `{code, bonus, balance}`; те же проверки, что у кассы (`404 promo`, `400 code expired/exhausted/discountAtCheckout`, один раз на игрока), `staff_id` погашения — NULL; гость или «проходящий» — `403 guest`; после 8 неверных/использованных кодов за 10 минут — `429 rateLimited {reason: promoAttempts}` (счётчик в памяти сервера). Агент: IPC `wallet.redeemPromo`; Tauri `wallet_redeem_promo`; шелл: карточка «Промокод» в кошельке |
| D-89 | «Оплатить на кассе» только для постоплаты кассы: сеанс получает `payAtDesk: true` (вне контракта), когда он не предоплачен и открыт кассой (`sessions.origin = cashier`). Только такой сеанс агент не даёт закончить или выйти с ПК (`forbidden payAtDesk`), и только на нём шелл показывает «Оплатить на кассе» вместо «Завершить и выйти». Свой сеанс участника с баланса (автостарт, сервер останавливает его, когда деньги кончаются) — открытый, но выйти из него можно. Подпись релиза: `sign.ps1` подписывает `publishedAt` с миллисекундами, как в манифесте; `verify-release.sh` в релизе проверяет подписи публичным ключом репозитория |
| D-90 | Время по сумме на кассе: `amount` (вне контракта) у квоты, посадки клиента и гостя и продления; минуты считает сервер в транзакции действия — наибольшее целое число минут, чья цена `Pricing.Compute` (процент дня, лучшая скидка) не больше суммы, от 5 мин (`min_minutes` тарифа) до 24 ч и `max_minutes` (у продления — минус купленное). Округление вниз до целой минуты: списывается цена этих минут, она ≤ суммы, остаток неполной минуты не продаётся и остаётся у клиента (гость платит ровно цену, D-48). Меньше самой короткой покупки — `409 amountTooLow {minutes, total}`; пакет и постоплата по сумме — `400 amount package/postpaid`. `minutes` в теле остаётся (его требует контракт) и не учитывается |
| D-91 | Исправление пополнения кассы: `POST /admin/wallet/topup/cancel` (вне контракта) отменяет простое пополнение кассы тем же способом и снимает его бонус, с `amount` — в том же шаге проводит правильное. Только в смене, которая его приняла, пока она открыта; один раз; не оплату посадки/продления/долга и не пополнение ключом API (`409 notCorrectable`). Кто: владелец — любое пополнение кассы открытой смены; кассир — только своё и в первые 15 минут (как аннулирование бара, D-56), при `limits.cashOutOwnerOnly` — без выдачи наличных. Уже потраченное не отменяется и не отменяется частично: `409 topUpSpent {spendable, required}` (кассир тогда решает с владельцем). Проводки — `topUp` −сумма и `bonus` −бонус с `meta.kind = topUpCancel`, поэтому X/Z, ящик, «Принято за смену» и отчёты сходятся сами; X/Z — ещё `topUpCancels`/`topUpCancelCount`. Журнал `topUpCancel` вне перечня `AdminAuditAction` (как D-44): в журнал и флаги `adminControl` не попадает, а идёт отдельным `corrections` и счётчиками кассира `topUpCancels`/`topUpCancelled`; `suspicious` — как у аннулирования бара. Бонусы автоматизации за ошибочное пополнение снимаются вместе с ним, у правильного — как если бы оно было одно (D-129) |
| D-92 | Регистрация без строгой формы. Касса: обязательно только имя; `username` в `POST /admin/clients` необязателен (контракт требует его, маршрут читает тело сам): пусто — сервер делает уникальный латинский логин (`Logins`: цифры телефона, если он указан и свободен, иначе имя транслитом — русская и узбекская кириллица, диакритика снимается, два первых слова через точку, до 24 символов, `player` для другой письменности; при совпадении — наименьшее число: `ivan.petrov2`; генерация с одной основы под advisory-блокировкой) и возвращает его в карточке клиента; введённый логин — как раньше (3–32, уникален, `400 username min/max/taken`), а номер телефона в логине хранится цифрами. Вход по паролю принимает телефон в любом написании (`+998 (90) 123-45-67` → логин `998901234567`, счётчик неудач — по цифрам). Самостоятельная регистрация (вне контракта): `POST /auth/register {pcId, hwid, displayName, username?, password, acceptRules?, locale?}` от агента (`AuthMode.Agent`), ответ — как у `POST /auth/login` (игрок сразу вошёл, агент хранит токены так же); только при `settings.limits.selfSignup = true` (по умолчанию выключено: аккаунт без кассы — решение владельца; иначе `403 selfSignupDisabled`); переключатель — часть конфигурации ПК (смена — новая версия и `refreshConfig`, `shell.club.selfSignup`). Аккаунт — `member` с нулевым балансом, без группы и карты, с профилем клуба (телефон, если логин — телефон), `users.signup_pc_id` (M0023); пароль 4–64; при правилах клуба (`rulesText`) — `400 acceptRules required` без согласия; не больше 5 аккаунтов с одного ПК за час (`429 rateLimited {reason: signupLimit, retryAfterSec}`, счёт под блокировкой ПК); запись журнала `clientSelfSignup` (без сотрудника, с ПК). Вебхука нет: события вебхуков — перечисление контракта. Мобильному приложению нужен свой вход: маршрут доверяет подписанным запросам агента ПК. Агент: IPC `auth.register` (auth: hello, только онлайн); Tauri `auth_register`; шелл: «Создать аккаунт» на экране входа (имя, логин или телефон, пароль дважды, согласие с правилами), касса: «Экран игрока» → «Регистрация на ПК» |
| D-93 | «Интерфейс и логотипы» (вне контракта): владелец загружает картинки клуба `POST /admin/media?kind=logo\|wallpaper\|banner\|screensaver\|other` (сырое тело, ≤ 5 МБ; принимаются только PNG/JPEG/WebP/GIF по первым байтам — SVG/HTML не пройдут), хранятся в БД (`club_media`, M0024), отдаются всем `GET /api/v1/media/{id}` (immutable, nosniff, CSP sandbox); в настройках — путь `/api/v1/media/{id}`, касса и агент дописывают адрес своего сервера. `branding.theme` (`default`/`light`/`neon`, иначе `400 branding.theme enum`) — тема ПК клуба (вместо всегда `default`); выбор игрока (D-86) поверх. Логотип: экран входа, заставка, верхняя панель ПК, лента кассы, каждый чек. Касса: пункт «Интерфейс и логотипы» (название, цвет, логотип и обои файлом или ссылкой, тема ПК, предпросмотр); «Экран игрока» ссылается туда |
| D-94 | Удаление клиента (вне контракта): `DELETE /admin/clients/{id}`, только владелец. Отказ, пока клиент играет (`409 playing`) или на балансе деньги/долг (`409 balance {balance}`). Клиент мягко удаляется (`deleted_at`): пропадает из списков, логин становится `del-…`, карта освобождается, все токены отзываются (`userRevoked deleted` на ПК); ledger, сеансы и журнал остаются, в журнале `clientDelete` — имя и прежний логин. Касса: «Удалить клиента» в карточке клиента с подтверждением |
| D-95 | Подпись ПК на экране игрока (вне контракта): `settings.branding.pcLabel {format: nameZone\|name\|number, large, lock, idle, topBar}`, раздел «Интерфейс и логотипы». На ПК уходит как `shell.club.pcLabel`; без настройки — название и зона везде, как раньше. `large` — крупный номер на экране входа и заставке, читается через зал. Неверный формат — `400 branding.pcLabel.format enum`, не булево — `400 branding.pcLabel.<поле> type`. Название и номер самих ПК по-прежнему меняются в «Зал и устройства». |
| D-96 | Касса больше не «сажает» гостя без проверки на ПК: ни один ПК не входит по одному слову сервера. Место гостя с улицы (`POST /admin/sessions/guest`, и разовое, и «Открыть постоплату» на нескольких ПК) получает код из 4 цифр (криптослучайный); в `sessions.guest_code_hash` (M0025) — только PBKDF2-хеш, сам код — один раз в ответе `201` (`guestCode`), касса показывает его крупно и называет гостю. Повтор с тем же `Idempotency-Key` (ответ потерян) выдаёт новый код, старый перестаёт действовать. «Гость» на ПК (`guestLogin {code}`) входит в такое место только с кодом: без кода — `400 code required`, неверный — `401 badCredentials {attemptsLeft}`, счётчик на ПК (`guestCode:<pcId>`) как у карт: 5 за 15 мин отказывают и верному коду. Сеанс места несёт `guestCode: true` — экран входа шелла показывает ввод кода вместо автовхода. Пересадка временного гостя (D-61) выдаёт новый код в ответе `move`. Места, открытые до обновления (без хеша), «Гость» больше не принимает — `403 pcOccupied`, касса пересаживает или завершает их. Без места гостя кнопка «Гость» работает как раньше (`Club:GuestLogin`); сеанс участника касса открывает как раньше, игрок входит своим логином, картой или QR. |
| D-97 | Трейлеры хранит сервер клуба (вне контракта): ПК больше не тянут ролик из интернета. `game_trailers` (M0026): на игру — откуда (`origin`: `link` — ссылка карточки/сида, `found` — найден в Steam, `upload`), `source_url`, `status` `pending`→`ready`/`failed` с `reason` (`notAVideo`, `streamingFormat`, `tooLarge`, `unavailable`, `unreachable`, `notFound`, `removed`, `fileLost`), тип, размер, sha256; файл — на диске `Trailers:StoragePath` (`data/trailers/{fileId}.mp4\|webm`; видео слишком велико для `bytea`, потерянный с диском файл скачивается снова). Владелец: `POST /admin/games/{id}/trailer` — сырое тело MP4 (H.264) или WebM ≤ 500 МБ (`Trailers:MaxBytes`), тип по первым байтам (`ftyp`, кроме HEIF/AVIF/QuickTime; EBML с DocType `webm`), потоком на диск, иначе `400 file format\|max\|required`; загрузка заменяет ссылку карточки (`videoUrl = null`, игра — клубная) и её не трогают ни поиск, ни сид; `DELETE …/trailer` — убрать (поиск игру больше не трогает); `POST /admin/games/trailers/find` — «Найти трейлеры» `{queued, gameIds}`. `TrailerWorker` (фоновый): ссылку (`http(s)`) карточки или сида скачивает один раз — только публичные адреса (как вебхуки), ≤ 5 переадресаций, тайм-аут; страница видеосайта (YouTube…) отклоняется без запроса, HTML — `notAVideo`, плейлист HLS/DASH — `streamingFormat`, сверх лимита — `tooLarge`, 4xx — `unavailable`; нет ответа/5xx — повтор через 1, 10, 60 мин, затем `unreachable`. Игре без ролика (при сиде, новой/изменённой карточке без ссылки) `SteamTrailerFinder` ищет ролик: Steam-игра — `appdetails?appids={id}&filters=movies`, иначе `storesearch` по названию и только точное совпадение (регистр, пунктуация, ™®© не в счёт); из роликов (сначала highlight) — первый с прямым файлом, лучшее качество (цель клуба — 1080p): mp4 `max`, webm `max`, лишь без них `480`; HLS/DASH-только ролики пропускаются; один запрос в секунду, через `ITrailerWeb` (в тестах — подставной). `GET /api/v1/trailers/{fileId}` — всем, с Range (`206`/`416`), immutable, nosniff. В `GET /games` агенту `videoUrl` — путь копии `/api/v1/trailers/{id}`, пока её нет — исходная ссылка (не страница/плейлист), `videoSourceUrl` (новое поле `Game`) — исходная ссылка; агент дописывает адрес сервера (и для игр), с `mediaCache.videos` кеширует копию, иначе ПК играет её с сервера по локальной сети; шелл при ошибке копии один раз пробует исходную ссылку, `preload=metadata`, арт виден до первого кадра. Касса: в карточке «Загрузить видео» с прогрессом, статус копии («Скачивается…», «Готово · 1920×1080 · 64 МБ», ниже 1080p — предупреждение, «Не удалось: …»), предпросмотр копии; в каталоге — колонка «Ролик» и «Найти трейлеры». Ссылка владельца, не давшая ролика (`notAVideo`, `streamingFormat`, `tooLarge`, `unreachable` после повторов, `unavailable`), сама (и по «Найти трейлеры») уступает поиску как у игры без ролика: строка хранит её и причину (`failed_link`, `failed_reason`, M0027), найденный файл её заменяет, сид и повторное сохранение той же карточки её не возвращают, новая ссылка владельца — снова его; загрузку, готовую ссылку и удалённый владельцем ролик поиск не трогает. Касса: «Ссылка не подошла (YouTube) — найден в Steam · 1920×1080 · 64 МБ» Поле `Game.videoSourceUrl` — вне контракта: `server/contracts/openapi.yaml` повторяет club-contracts@REF и не правится здесь. |
| D-98 | Код гостя с кассы отменён (решение владельца, заменяет коды D-96): касса больше не выдаёт код ни при предоплате, ни при постоплате, ни при пересадке — ПК сам впускает гостя, которого посадила касса, как до D-96. Место, у которого ещё остался код с прежней версии, спрашивает его; пересадка код снимает. Остаётся из D-96: касса снимает только свою блокировку, блокировку игрока открывает только его PIN или пароль; зарегистрированный клиент входит своим логином. |
| D-99 | Игру игрока закрывает только то, что должно её закрыть, и сначала мягко. Шелл: игровой режим — множество запущенных игр (`game_mode.rs`), а не один флаг — выход игры B или неудачный запуск второй не выключают режим, пока идёт игра A; после каждого `auth.hello` (перезапуск шелла, переподключение) шелл спрашивает `games.running` и восстанавливает игровой режим с pid игр в списке разрешённых — раньше новый шелл сворачивал игру каждые 3 с; React-стор тоже перечитывает список игр. Агент: job-объект игры больше не KILL_ON_JOB_CLOSE — выход агента (обновление, сбой) не убивает игры; трекер пишет `cache\running-games.json` (pid и время старта процесса, сеанс, аренда), новый агент забирает игры открытого сеанса обратно (новый job, отчёт о выходе, аренда освобождается по id), игру закончившегося сеанса закрывает. Пакет агента или шелла — и обязательный — ставится только на свободном ПК. Конец сеанса (в т. ч. время вышло): игре сначала шлётся закрытие из сессии игрока (`taskkill /PID … /T` без `/F` от имени kiosk), через `games.killGraceSec` (10 с) — убийство; агент, перезапустившийся после конца времени, даёт обычные `session.graceSec` (60 с). Передача от лаунчера ждёт преемника 60 с после раннего выхода (15 с после долгой игры); клиент лаунчера, на котором идёт другая игра, не убивается — ни при возврате пулового аккаунта (убивается, когда игра закончится), ни для смены аккаунта (второй запуск — `409 conflict launcherInUse`). Античит во время игры: при первой неудаче — предупреждение игроку (`admin.message`), убийство и блокировка — только при критической находке три проверки подряд. Аренда пула продлевается за 5 мин до конца (`POST /games/{id}/accounts/{leaseId}/renew` — вне контракта, есть в мок-сервере; сервер v1 пул не реализует); истёкшая аренда игры открытого сеанса удерживается (запись в лог), игра не закрывается. Сторож пинга шелла считает по монотонным часам (сброс после сна сохранён); во время игры шелл не убивается — только разрыв соединения, молчащий шелл завершается, когда игр нет, и только его процесс (не дерево), сверяя время старта. Автоблокировка по простою агента (сессия 0 не видит ввода игрока) отключена, блокировка по простою никогда не срабатывает во время игры — это делает шелл (`idleTimeoutSec`, в игре на паузе). |
| D-100 | Игрока больше не «выкидывает» из аккаунта по ошибкам связи. (1) Отказ `401 userToken` завершает вход только тогда, когда запрос нёс токен игрока и этот токен всё ещё текущий: запрос без токена (вход из офлайн-кэша) и ответ на запрос, ушедший до нового входа, игрока не трогают. Вход по паролю при сбое сервера (5xx, тайм-аут, нет связи) повторяется (2 попытки за ~3 с) и только потом идёт в офлайн-кэш; вход из кэша сбрасывает любой прежний токен игрока. Когда сервер вернулся, агент получает токен такому входу вызовом вне контракта `POST /agents/{pcId}/players/{userId}/token` (авторизация агента; токен выдаётся только игроку открытого сеанса этого ПК — иначе `403 notSessionPlayer`, заблокированному — `403 banned`, неизвестному — `404 user`; ответ как у входа, без `offlineHash`). Выбран этот путь, а не повторный вход сохранённым паролем: агент не хранит пароль в памяти, а ПК без сеанса игрока ничьего токена не получит. Вход из кэша без сеанса на этом ПК через 30 с после возврата сервера просит войти заново (`auth.expired tokenExpired`) — у игрока ничего не запущено. (2) После перезапуска агента `auth.status` ждёт восстановления игрока (до 10 с, меньше тайм-аута запроса шелла 15 с); после восстановления агент шлёт `session.updated`, а шелл на `session.updated` открытого сеанса без игрока перечитывает `auth.status` (не чаще раза в 5 с). (3) Подсказка «Вы ещё здесь?» сравнивает секунды бездействия со своим порогом (10 мин), а не с флагом киоска (5 мин); любой ввод, включая геймпад (теперь сбрасывает и таймер киоска `kiosk_idle_reset`), и любая запущенная игра или программа отменяют отсчёт; предоплаченное время гостя по бездействию не завершается (гость не может ни заблокировать, ни войти заново), постоплата по-прежнему зовёт администратора. (4) Ответ `heartbeat` несёт вне контракта `playerToken {userId, expiresAt}` — токен ПК после продления; агент переносит срок к себе, и игрок, сидящий дольше `Auth:UserTokenHours`, не выходит по устаревшему сроку, когда сеанс кончается. (5) Блокировка из-за конца входа (`SessionLockOrigin.SignIn`) у предоплаченного сеанса гостя останавливает часы: агент ставит таймер на паузу и шлёт событие `locked` с `data {origin: signIn, clockStopped: true}` (вне контракта); сервер для временного гостя останавливает учёт (`running_since = null`, `ends_at = null`, состояние остаётся `locked`), поэтому ни истечение времени, ни выход гостя по нему (D-28) не наступают; `unlocked` или пересадка запускают часы с того же места, завершение кассой возвращает неиспользованное время. Блокировки игрока, кассы и участника идут по прежнему правилу (D-12). `server/contracts/openapi.yaml` не правится. |
| D-101 | Деньги владельца не попадают в смену кассира (решение владельца). Денежная операция владельца на кассе (не ключа API) — пополнение (и его отмена/исправление), оплата места и продления, выдача гостю наличных, списание долга, продажа бара и её аннулирование — операция владельца: её строки `ledger_entries`, запись журнала и продажа `shop_sales` получают `owner_op = true` и `shift_id NULL` (M0028; `shop_sales.shift_id` теперь может быть NULL только у операции владельца), даже при открытой смене. Поэтому их нет в X/Z, «Ожидается в кассе», «Принято за смену» и ленте смены; наличные владельца — у него на руках, ящик кассира они не меняют (выдача гостю владельцем не проверяет ящик). Смена для них не нужна (`RequireOpenAsync` владельца не держит), касса владельца не блокирует деньги без смены и пишет «Операция владельца: не войдёт в смену кассира». Остаются в смене: открытие/закрытие, внесение/изъятие (это деньги самого ящика), исправление владельцем пополнения кассира (идёт в ту смену), окончание сеанса, пересадка и прочие не денежные действия. Свою операцию берёт назад только владелец (`403 ownerOnly`), в любое время. Владелец видит их в `GET /admin/shift/operations?owner=true` (только владелец, иначе `403 ownerOnly`; не вместе с `shiftId`) — «Операции владельца» на странице «Смена», строки с меткой «Владелец» (`owner: true`), и в журнале контроля (`AdminAuditEntry.owner`, «Владелец» вместо «без смены»); правила контроля (`noShift`, `bigCash`, `sameClient`…) их не считают; отчёты за период (по датам) — считают. Поля `owner` и параметр `owner` — вне контракта. Кассир — как раньше. |
| D-102 | Удаление клиента со списанием баланса (вне контракта, дополняет D-94): `DELETE /admin/clients/{id}?writeOff=<баланс>` — владелец удаляет клиента, у которого есть деньги или долг, без возврата денег. `writeOff` — ровно тот баланс в тийинах, что видел владелец (долг — отрицательный); иное число — `409 balance {balance}` с текущим, не число — `400 writeOff format`. В одной транзакции: `adjustment` на −баланс без способа оплаты (`meta.kind = clientDelete`, операция владельца D-101: ни в какой смене, не наличные, не выручка), затем удаление как в D-94; запись `clientDelete` несёт сумму (`amount` — модуль, `meta.writtenOff` — со знаком). Пока клиент играет — по-прежнему `409 playing`. Касса: в зоне удаления карточки сумма баланса или долга и кнопка «Удалить и списать баланс», второе подтверждение «Да, удалить»; изменившийся баланс — отказ с новой суммой и повторное подтверждение. |
| D-103 | Пароль клиента через кассу — постоянный, не временный (решение владельца). В карточке клиента вместо «Сбросить пароль» — поле «Новый пароль» (показать/скрыть, «Сгенерировать» — 8 символов без похожих букв) и «Сменить пароль» (от 4 символов); касса пишет «Пароль изменён». Сервер не менялся: `POST /admin/clients/{id}/password` и раньше ставил обычный пароль (флага «сменить при входе» нет и не появляется), токены игрока отзываются, счётчик неудачных входов сбрасывается. В форме нового клиента пароль вводится или генерируется так же; пустое поле — касса генерирует и показывает его один раз как «Пароль клиента». |
| D-104 | Пол игрока обязателен при регистрации (решение владельца). `users.gender` (M0029): `male` \| `female`, NULL — аккаунт, созданный раньше (касса пишет «Пол не указан» и ставит его в карточке; обратно в NULL не сбрасывается). Каждый новый аккаунт — с полом: касса `POST /admin/clients` без него — `400 gender required`, иное значение — `400 gender enum` (другого пути создания на кассе нет: «+ Новый клиент» на карте ведёт в ту же форму); игрок на ПК `POST /auth/register` — так же, проверяют и шелл (`auth_register`, Rust), и агент до сервера. `gender` возвращается в `AdminClient` (список, карточка) и в подборе клиента (`/admin/clients/lookup`), меняется `PATCH /admin/clients/{id} {gender}`. Касса: в форме нового клиента и в карточке — «Мужской / Женский» без выбора по умолчанию, без выбора «Создать» отвечает «Укажите пол клиента»; шелл: в форме «Новый аккаунт» две большие кнопки «Мужской / Женский», без выбора — «Выберите пол». Поля вне контракта сервера (`server/contracts/openapi.*` не правится); в контракте клиента `RegisterAuthRequest.gender` и `AuthRegisterRequest.gender` (C#, зеркала TS/Rust перегенерированы). |
| D-105 | Конструктор экранов игрока (вне контракта), раздел «Интерфейс и логотипы»: `settings.branding.lock\|idle\|desktop` — `logo {show, position, size, name}` (место: вход — `topLeft\|topCenter\|topRight\|center` (над карточкой входа); заставка — ещё `bottomLeft\|bottomRight`, `center` над часами, `bottomLeft` только без тарифов; верхняя панель — только слева; размер `s\|m\|l\|xl`, в панели без `xl`; `m` — нынешний размер), `wallpaperUrl` (своя картинка экрана: загрузка `/api/v1/media/…` или http(s)), `dim` 0–80 %, `blur`, переключатели (`clock`, `language` — вход; `clock`, `prices`, `freeBadge` — заставка), тексты `title`/`subtitle` (вход, ≤ 60/120) и `cta` (заставка, ≤ 60) по `ru/uz/en` — пустой язык берёт встроенную строку; `branding.font` `unbounded\|inter\|mono` (только встроенные шрифты), `branding.tint` `#RRGGBB` — тон плашек входа и заставки. Ошибки — `400 branding.<поле> enum\|type\|format\|min\|max\|schema`. На ПК — `shell.club.look` (`ShellLook`), только если владелец задал что-то из этого; иначе экраны как раньше. Картинка экрана разрешается на сервере: своя, иначе обои клуба (вход, рабочий стол); у заставки — только своя (иначе слайды, свои слайды D-87 важнее). Агент дописывает адрес сервера лишь к `club.logoUrl`/`wallpaperUrl`, поэтому сервер кладёт в `wallpaperUrl` серверную картинку экрана, если обои клуба — внешняя ссылка, а шелл берёт адрес сервера оттуда. Шелл сам делает тон читаемым для текста темы (4,5:1), при своём затемнении верх и низ не светлее 55 %/80 %. «Позвать администратора» и кнопки питания — прежние `features.callAdmin`/`lockScreenPower`, конструктор показывает те же переключатели. Касса: вкладки «Экран входа / Заставка / Рабочий стол», живой предпросмотр каждого экрана (холст 1920×1080 в масштабе, язык RU/UZ/EN), предупреждения о контрасте акцента и тона. Мок шелла: `?look=poster\|minimal\|<json>`, `?logo=demo`. |
| D-106 | Отдельный бонусный счёт (решение владельца: «бонусные деньги только на время»; отвечает Q-1, отменяет D-9). Каждое начисление бонуса — бонус ступени пополнения, акция x2 (D-84), промокод кассы и игрока (D-88), награда автоматизации — идёт на `wallets.bonus_balance`, не на основной баланс. Строка `ledger_entries` знает свой счёт (`account`: `main` \| `bonus`, M0030; все прежние строки — `main`), её `balance_after` — остаток своего счёта; строка бонусного счёта — без способа оплаты и только `bonus`, `charge`, `refund` или `adjustment` (CHECK). Всё решает `Ledger.PostAsync`, вызывающие не меняются: `bonus` — бонусный счёт; `charge` (всё игровое время: предоплата места на кассе и на ПК, продление, пакет, автопродление, постоплата при окончании, офлайн-повтор) — сначала бонусы, остаток с основного (две строки одной операции, бонусная — «… · бонусы»); `refund` неиспользованного времени — сначала на бонусный счёт, сколько этот сеанс с него взял, остаток на основной (бонус никогда не превращается в деньги). Бар (касса и ПК), выдача гостю наличных, списание долга, отмена покупки — только основной; бонусный счёт не уходит в минус (переплата и долг — на основном). Проверки денег на время считают основной + бонусы (+ лимит долга постоплаты: открытие, возобновление, тик); бар — только основной, а идущую постоплату сначала покрывают бонусы (`SpendableAsync`). Отмена/исправление пополнения (D-91) снимает его бонус с того счёта, куда он пришёл (пополнение до M0030 — с основного); потраченный бонус, как и деньги, не отменяется и не отменяется частично: `409 topUpSpent {account: bonus, spendable, required}` (конец сеанса кассой возвращает неиспользованное время на бонусы — после этого отменить можно). Удаление клиента (D-94/D-102) списывает и бонусы (`adjustment` бонусного счёта, `meta.kind = clientDelete`, в журнале `meta.bonusWrittenOff`); бонусы удаление не держат, `409 balance` называет их `bonus`. Существующие основные балансы не трогаются: бонусные деньги в них уже не отличить. Отчёты: «Сеансы» X/Z и «Выручка сеансов» по-прежнему всё проданное время; бонусы в деньги кассы не входят — X/Z, «Ожидается в кассе», «Принято за смену» не меняются; X/Z — ещё `bonusSpent` (время, оплаченное бонусами, за вычетом их возвратов), `bonuses` — как раньше начисленное; отчёты за период — `totals.bonusSpent`/`bonuses`. `lifetime_spent` считает время с обоих счетов, как раньше. Вне контракта сервера (`server/contracts/openapi.*` не правится): `bonus` в `AdminSeatUser`/`AdminMember` (карта), настоящий `bonus` в `AdminClient` и подборе клиента (был 0), `bonusBalance` в ответе промокода (касса и ПК), `bonusSpent` в X/Z и отчётах, `bonus` у `409 balance`, `account` у `topUpSpent`, `User.bonus` (вход, профиль) и `Transaction.bonus` (`true` у строки бонусного счёта); `Balance.bonus` контракта теперь не 0. В контракте клиента `User.bonus`, `Transaction.bonus` (C#, зеркала TS/Rust перегенерированы). Агент: бонус идёт в снимок игрока и офлайн-кэш (`walletUpdated`, `wallet.balance`), офлайн-покупка времени — сначала из кэшированных бонусов. Касса: карточка клиента — «Бонусы … только на игровое время», зона удаления — «Бонусы … тоже будут списаны»; подбор клиента — бонусы под балансом; карта и продление — строка «Бонусами (только на время)», «Доплата» и касса просят только остаток; бар — «Бонусы в баре не действуют»; пополнение — «Бонус … на бонусный счёт»; X/Z и чек — «Бонусы начислено», «Бонусами за время»; отчёты — строка о бонусах. Шелл: кошелёк и строка состояния показывают бонусы отдельно с подсказкой «Бонусы — только на время», покупка времени — «Бонусами … / Баланс после», корзина бара — «Бонусы в баре не действуют», в истории у бонусной строки «Бонусы после». Мок-сервер и мок шелла — так же. |
| D-107 | Дата рождения обязательна при регистрации, подарок на день рождения (решение владельца: «при создании аккаунта обязательно указать день рождения, бонусы подарки будут»). `users.birth_date` (M0031, `date`, одна на человека — на уровне сети, не клуба), NULL — аккаунт, созданный раньше. Касса `POST /admin/clients` без неё — `400 birthDate required`, не дата `YYYY-MM-DD` — `format`, в будущем — `future`, младше 5 лет — `min`, старше 100 — `max` (возраст на местную дату клуба); то же у игрока на ПК `POST /auth/register` (проверяют и шелл — три списка день/месяц/год, и Tauri-команда, и агент — формат). Дата заполняет и прежний `client_profiles.birth_year`. `AdminClient` (список, карточка) и подбор клиента отдают `birthDate`, `age`, `minor` (по `limits.minorAge`); `PATCH /admin/clients/{id} {birthDate}` ставит/меняет (кассир и владелец; `null` — `400 required`, обратно в NULL не сбрасывается), каждое изменение — в журнал `clientBirthDate {before, after, clientName}` (вне `AdminAuditAction` контракта, поэтому не в `log`, а в `ControlReport.birthDates`; в «Контроле» — «Изменения даты рождения»). Игрок без даты: шелл перед выбором тарифа (и в «Тарифах» кошелька) один раз просит её указать — `profile.update {birthDate}` → `PATCH /users/{id} {birthDate}`, принимается только пока даты нет, затем `403 forbidden birthDateLocked` (менять может только касса — чтобы несовершеннолетний не «исправил» возраст); дата игрока тоже в журнале (`staff_id` NULL, `meta.byPlayer`). Сервер — авторитет: покупка игрока на ПК (`POST /sessions`, `/sessions/quote`, `/extend`) без даты — `403 policyDenied birthDateRequired`; касса может посадить такого клиента вне запретных часов (карточка и место показывают «Нет даты рождения»). `User.birthDate` (вход, профиль) — шелл знает, спрашивать ли. **Подарок**: правило «День рождения» в «Автоматизации» — отдельный раздел настроек `settings.birthdayGift {enabled, amount, windowDays, text}` (не в `automation`: `AdminRuleTrigger` контракта — закрытый список, а каждый ответ сервера сверяется с контрактом); по умолчанию выключен, 20 000 сум, ±3 дня — владельцу остаётся включить. Включённый: участник (member/vip, не гость, не сотрудник), у которого день рождения (местная дата клуба; 29 февраля — 28-го в невисокосный год) в пределах `windowDays` дней до/после сегодня, получает `amount` на **бонусный счёт** (D-106, только на время; `bonus` «Подарок на день рождения», `meta {kind: birthdayGift, year}`) и сообщение на ПК (`message`; пустой `text` — «С днём рождения! +N бонусов», `{bonus}` — сумма) — при открытии сеанса (киоск и касса) или минутой клуба для уже идущего сеанса. Один раз за «год дня рождения» во всей сети: `rule_firings (rule_id = birthdayGift, target birthday:{userId}:{year})` под блокировкой игрока, проверка по всем клубам сети; такие строки обслуживание хранит 400 дней (остальные — 30). Консоль показывает «За год: N» (`fired` за 365 дней, `lastFiredAt`). Вне контракта сервера (`server/contracts/openapi.*` не правится): `birthDate` в `AdminClientCreateRequest`/`UpdateRequest`, `birthDate`/`age`/`minor` в `AdminClient` и подборе, `settings.birthdayGift`, `ControlReport.birthDates`, `User.birthDate`, `birthDate` в `PATCH /users/{id}` и `POST /auth/register`. В контракте клиента `User.BirthDate`, `ProfileUpdateRequest.BirthDate`, `RegisterAuthRequest.BirthDate`, `AuthRegisterRequest.BirthDate` (C#, зеркала TS/Rust перегенерированы). Мок-сервер (`minors.ts`) и мок шелла (`?birth=none\|minor`) — так же. **Изменено владельцем в 1.0.32** («сразу логин должен быть без всяких спрашиваний»): на ПК дату рождения больше не спрашивают — ни окна «Укажите дату рождения» после входа, ни подсказки в «Тарифах» кошелька (`BirthDateModal` и `needsBirthDate` удалены). Дата обязательна только при создании аккаунта (касса, самостоятельная регистрация на ПК), у старых аккаунтов её вносит касса. Сервер: покупка игрока на ПК (`POST /sessions`, `/sessions/quote`, `/extend`) без даты вне запретных часов больше **не** отклоняется (проверка `kiosk` из `CheckRules` убрана); в запретные часы D-108 возраст неизвестен — по-прежнему `403 policyDenied birthDateRequired`, и шелл показывает это во весь экран входа: «Ночью играть можно только с датой рождения — укажите её на кассе» (без ввода на ПК). `PATCH /users/{id} {birthDate}` остаётся (шелл им не пользуется). Мок-сервер (`minors.ts`) и мок шелла — так же. |
| D-108 | Ночной запрет для несовершеннолетних (решение владельца: «несовершеннолетним после 22:00 не откроется комп, даже если у него есть аккаунт»). Настройки владельца — «Настройки клуба» → «Ограничения»: `limits.minorCurfewEnabled` (вне контракта, по умолчанию вкл.), `limits.minorAge` (18), `limits.minorCurfew` (начало, 22:00), `limits.minorCurfewEnd` (вне контракта, конец, 06:00; `400 limits.minorCurfewEnd format`); окно через полночь, если начало позже конца. Несовершеннолетний — младше `minorAge` на местную дату клуба по `users.birth_date`; **без даты рождения — как несовершеннолетний** (никогда не взрослый), отказ тогда `birthDateRequired` («Укажите дату рождения»). Касается member/vip; гости без аккаунта (транзитные, кассовые) и сотрудники — нет: даты рождения у гостя нет, **за гостя отвечает касса**. Сервер — авторитет: в запретные часы несовершеннолетний не начинает сеанс (место с кассы, покупка на ПК, пакет, постоплата с кассы), не возобновляет (resume, пересадка паузы) и не продлевает (касса, ПК, автопродление) — `403 policyDenied minorCurfew {from, to}`, текст «Несовершеннолетним нельзя играть с 22:00 до 06:00»; вход на ПК — `403 forbidden ageRestricted {from, to}`. Покупка/продление, которые ещё шли бы к началу запрета, **отклоняются** (не урезаются: пакет не возвращается, а урезанная покупка взяла бы деньги за минуты, о которых не просили) — `400 validation minutes curfew {maxMinutes, from, to}`, где `maxMinutes` — целые минуты, которые ещё помещаются после уже купленного; касса и ПК пишут «… можно не больше N мин». Постоплата до начала запрета открывается и закрывается в его начале. Идущий сеанс несовершеннолетнего (купленный до смены настроек, пауза, место без даты рождения): тик сеансов предупреждает за 10 и 5 минут (`notification` на ПК, отметка `session_events server/curfewWarning` — перезапуск не повторяет) и в начале запрета завершает его как касса: `admin` с возвратом неиспользованного почасового времени (сначала на бонусный счёт, D-106), `endSession` для агента, игрок выходит из ПК (`userRevoked sessionEnded` — ПК блокируется как после завершения кассой), событие `server/curfewEnd`; конец считается в начале запрета, если тик в пределах 2 минут от него, иначе «сейчас». Только для ПК со свежим heartbeat и пустой очередью — офлайн-ПК решает агент. Касса: бейдж «до 18» (`limits.minorAge`) в карточке клиента, на плитке и карточке места (`AdminSeatUser.minor`, `AdminOverview.minorAge`), «Нет даты рождения» (`noBirthDate`), заметка места `AdminSeat.curfew {at, ended, userName}` — «Ночной запрет для несовершеннолетних: сеанс завершится в 22:00» за час до начала и «… завершён в 22:00, неиспользованное время возвращено» 30 минут после. Владелец не обходит запрет для отдельного сеанса — только меняет настройки. **Агент офлайн**: сервер кладёт `offline.minorCurfew {enabled, minorAge, from, to}` в конфиг агента (смена этих настроек повышает версию конфига); офлайн-покупка игрока по закэшированной дате рождения в запретные часы — `policyDenied minorCurfew`, а вне их офлайн-сеанс урезается до начала запрета (офлайн-бюджет и так урезается). Пробел: сеанс, который шёл онлайн и ушёл офлайн до 22:00 с купленным временем за 22:00 (такое возможно только после смены настроек), агент сам не завершает — сервер завершит его, когда ПК вернётся. Мок-сервер (`minors.ts`) и мок шелла (`?curfew=now\|soon`) — те же правила. |
| D-109 | Предупреждение «мало осталось времени» (решение владельца: «когда на счёте мало денег — предупредить: 10, 7, 5 минут, даже в играх»; переделывает «каждые 3 минуты с 15», 1.0.25). **Когда.** По умолчанию за 10, 7 и 5 минут и всегда в последнюю минуту, каждое — один раз за сеанс. Список минут — настройка владельца `limits.warningMinutes` (вне контракта: целые 1–120, не больше 8; `null`/нет — 10, 7, 5; `[]` — только последняя минута; иное — `400 limits.warningMinutes format\|min\|max`), касса: «Экран игрока → Ограничения → Предупреждать за» («10, 7, 5», через запятую). На ПК — `AgentServerConfig.session.warningMinutes` (без 1: её агент добавляет сам), смена списка поднимает `config_version` и шлёт `refreshConfig`. Агент: `session.warningMinutes` по умолчанию `[10, 7, 5]`; нетронутые прежние значения `agent.json` (`[10, 5, 1]`, `[15, 12, 9, 6, 3, 1]`) читаются как новое по умолчанию (сервер список с 1 не шлёт, поэтому их не спутать с выбором владельца). **Что считается «осталось».** Предоплата — купленное время, его считает таймер агента (`SessionTimer`); продление возвращает пороги выше нового остатка. Постоплата с потолком (своя оплата по факту на ПК, место кассы с лимитом долга) — сколько минут ещё оплачивают баланс + бонусы (D-106: бонусы платят за время) + лимит по текущей цене сеанса: тик сервера (`SessionTickWorker.WarnAsync`, то же правило, что и отсечка) кладёт порог в `warnings_sent` и шлёт `sessionUpdated`; пороги, достигнутые разом, — одно предупреждение с меньшим числом; пополнение, отодвинувшее конец, снимает порог, и он сработает снова. Агент показывает новый для него порог постоплаты как обычный `session.warning` (серверу его не повторяет); прежний `notification` «Деньги на балансе заканчиваются» (только по-русски) больше не шлётся. Постоплата кассы без потолка не кончается и не предупреждается; предоплата с автопродлением (`limits.autoExtendMinutes`) предупреждает по купленному блоку — агент не знает, хватит ли баланса на следующий. **Как видно.** Вне игры — тост шелла «Время заканчивается · Осталось 10 минут — пополните баланс или продлите время» (RU/UZ/EN, с числом, «Добавить время» → кошелёк), 10 с. В игре — родное окно поверх (`overlay`, вид `message`): плашка внизу с крупным числом минут, тем же текстом и подсказкой «Ctrl+Shift+H — продлить время» (HUD продлевает, не выходя из игры), 8 с; пока открыт HUD, плашка не перекрывает его. Плашка не перехватывает фокус: раньше каждое её появление (`show()` tao = `ShowWindow(SW_SHOW)`) активировало окно, и игра теряла клавиатуру (иная сворачивалась); теперь виды, прозрачные для мыши (`message`, `ads`), делаются `WS_EX_NOACTIVATE` и показываются `SW_SHOWNOACTIVATE` + `HWND_TOPMOST` (`SWP_NOACTIVATE`), скрываются тоже напрямую (`clubshell_winutil::window::show_no_activate/hide_window`); `lock` и `hud` — как раньше, с фокусом. Каждое предупреждение — короткий звук (два тона, `PlaySoundW` из памяти, асинхронно; в игре и вне её; громкость — системная). **Ограничение.** Окно видно поверх игры в окне и в «полноэкранном окне» (borderless), а на Windows 10/11 и поверх большинства «эксклюзивных» DX10–12 (оптимизации полноэкранного режима превращают их во flip-модель под DWM). Настоящий эксклюзивный режим (DX9, или оптимизации для игры отключены) владеет экраном: обычное окно над ним не рисуется — там игрок только слышит звук (и может открыть HUD хоткеем — игра, потеряв фокус, как правило выходит из эксклюзивного режима). Рисовать внутри кадра игры (как Steam/Discord, внедрением в swap chain) клуб не будет: это ловят античиты. Моки: шелл — `simulate.timeLeft(сек)`, `simulate.warningMinutes([...])`, оплата по факту предупреждает по деньгам, в игре мок шлёт `kiosk://overlay` как Rust; мок-сервер — `limits.warningMinutes` (проверка, версия конфига, `session.warningMinutes`). `server/contracts/openapi.*` не правится. |
| D-110 | Один ПК — одна запись, один номер — один ПК (баг владельца в 1.0.32: «Компы автоматически регистрируются бесконечно, например два ПК с номером 17»). **Причина.** HWID агента — SHA-256 от SMBIOS UUID, серийника платы, CPU, диска и MAC адаптера, через который идёт маршрут к серверу; он считался заново при каждом старте службы. Любая составляющая на одной загрузке могла выпасть или смениться: WMI-запрос, не ответивший за 10 с, пока грузится Windows (тогда компонента нет), маршрут через другой адаптер (Wi-Fi, второй порт, VPN), замена диска или сетевой карты. С другим HWID refresh отвечал `401 revoked` (HWID не совпал), агент регистрировался заново, а сервер по неизвестному HWID создавал новый ПК — и, найдя ПК с тем же MAC, давал ему номер, имя и место того ПК (pending, поэтому уникальный индекс `pcs_number`, только по одобренным, не мешал). Каждый новый вариант HWID — ещё одна запись «ПК 17»; одобрение такой записи отвечало `400 number taken`. **Сервер.** M0032: `pcs.machine_guid`, `pcs.mac_addresses text[]`, `pcs.duplicate_of`. Неизвестный HWID сначала ищет тот же ПК по идентичности машины: живой ПК клуба с общим MAC (основной или из списка), который либо `previousPcId` агента и запрос подписан его секретом (агент держит его ключи — HWID просто «уплыл»; так приходят и агенты до 1.0.33), либо имеет тот же `MachineGuid`, либо ждёт одобрения без другого `MachineGuid`. Найденный ПК получает новый HWID и регистрируется как известный: те же номер, имя, зона, место на карте, история, D-78 действует (под `enforce` без подписи — `403`, ничего не пишется); в лог — Warning «came with a new hardware id; recognised by its machine identity». Только MAC (подделывается, §9) одобренный ПК не называет: такой новый ПК — pending со свободным номером и `duplicate_of`. Клон без sysprep делит `MachineGuid`, но не MAC: отдельный ПК, даже со скопированными токенами и подписью эталона. Номер нового ПК: номер имени Windows (`PC-17`), если он и имя `PC-17` свободны, иначе следующий после наибольшего со свободным именем. Номер и имя (без учёта регистра) уникальны среди всех живых ПК, ожидающие тоже (`pcs_number`, `pcs_name`): `PATCH`/`POST /admin/pcs` — `400 number\|name taken` (контракт не объявляет там 409), регистрация, упёршаяся в гонку, — `409 conflict numberTaken\|hwidTaken` (агент повторит с backoff). **Чистка M0032** (без потери истории: всё мягким удалением, сеансы остаются на своих `pc_id`): в каждом номере клуба остаётся одобренный ПК (иначе с открытым сеансом, иначе слышанный последним, иначе старший); ожидающая копия без сеансов с MAC оставленного (или без MAC) — та же машина: снимается (`deleted_at`, `duplicate_of`), её агент вернётся на оставленный ПК подписанной регистрацией; остальные получают следующий свободный номер (сгенерированное имя за ним) и `duplicate_of`. Совпавшие имена получают «имя #номер». Down возвращает прежний индекс и убирает колонки, дубликаты не возвращает. **Объединение** (вне контракта): `POST /admin/pcs/{pcId}/merge {intoPcId}`, только владелец — оставленный ПК берёт машину дубликата (HWID, `MachineGuid`, MAC, железо, версии), сохраняет своё (номер, имя, зона, место, одобрение, история), секрет сбрасывается как при одобрении (у агента дубликата его нет), токены обоих отозваны, сокеты закрыты; дубликат мягко удаляется. `400 intoPcId required\|same`, `404 pc`, `409 pcBusy` при открытом сеансе на любом; журнал `pcMerge`. `adminPcs` вне контракта отдаёт `approved`, `duplicateOf`, `macAddress`. **Касса.** «Зал и устройства» → блок «Похоже на дубликаты»: «{дубликат} — похоже, тот же компьютер, что {ПК}», MAC, «Объединить с …» и «Удалить …», каждое с подтверждением (RU/UZ/EN); удаление ПК было и раньше в его панели. **Агент (1.0.33).** HWID, однажды посчитанный, хранится в `secure\hwid.json` вместе с хешами маркеров машины (UUID, серийники платы и диска, MAC физических адаптеров — включённых и нет, глобально администрируемых, без виртуальных/VPN по описанию); пока хоть один маркер совпадает, берётся сохранённый HWID — выпавший WMI или другой маршрут его больше не меняют, замена сетевой карты тоже (маркеры платы остаются). Ни одного общего маркера — диск клонирован с другого ПК: HWID считается заново, агент стирает унаследованные токены и `agent-identity.json` и регистрируется как новый ПК, а не работает под чужой записью. В регистрации вне контракта `machineGuid` (`HKLM\SOFTWARE\Microsoft\Cryptography`, 64-битный вид) и `macAddresses` (до 8). Перерегистрация только при отказе навсегда (`AgentCredentials.IsDefinitiveRejection`): `401` с `expired`/`reused`/`revoked` или без причины; `403` (страница прокси, WAF), `401 clockSkew`/`signature`/`clubKey`, `429`, `5xx` и сетевые ошибки — повтор refresh с backoff 3…60 с, без регистрации (то же при отказе сокета). Ожидание одобрения — повтор регистрации с тем же backoff, сервер новых записей не создаёт. **Образ.** `prepare-image.ps1` стирает и `secure\hwid.json`; клон, пропустивший скрипт, узнаёт себя по маркерам (выше), сервер — по MAC; sysprep не нужен. **Владельцу после обновления:** «Зал и устройства» → «Похоже на дубликаты» — объединить или удалить каждую запись; лишние ожидающие копии с тем же MAC миграция уже сняла. **Петля перезапусков службы** (на ПК клуба замок показывал «Потеряна связь со службой клуба»): по умолчанию хоста (`BackgroundServiceExceptionBehavior.StopHost`) упавший фоновый сервис агента останавливал всю службу, исключение в `StartAsync` любого — её старт, SCM перезапускал её через 5 с, и так по кругу; оболочка теряла канал, а каждый старт заново считал HWID — то есть ещё один шанс «уплыть» и стать новым ПК. Теперь каждый `IHostedService` агента обёрнут `SupervisedHostedService`: ошибка старта или падение воркера — Error в лог и перезапуск только этой подсистемы с backoff 5 с…5 мин, служба и канал оболочки живут; цикл связи с сервером (`ServerConnection`) после неожиданной ошибки тоже начинается заново (раньше связь пропадала до перезапуска службы) — без регистрации, сохранённые токены переиспользуются. `agent-identity.json` пишется атомарно (temp + move), как токены и `hwid.json`. MockServer повторяет правила (идентичность по MAC + `previousPcId`/`machineGuid`, без проверки подписи; свободный номер; уникальность номера и имени; `merge`; поля списка). Контракт мирроров: `AgentRegisterRequest.machineGuid/macAddresses` в TS/Rust перегенерированы. `server/contracts/openapi.*` не правится. |
| D-111 | «Логин не работает» на ПК после 1.0.32 (отчёт владельца: вход проходит, но «Начать игру» в «Выберите тариф» даёт ошибку, а цена — «примерно · сейчас нет связи с сервером клуба»). Разбор: вход сервер не запрещает ни аккаунту без даты рождения (в любой час, D-107/D-108 — чтобы её можно было указать), ни взрослому; запрещён только вход известного несовершеннолетнего в запретные часы (`403 forbidden ageRestricted {from, to}`), часы — местные клуба (`clubs.time_zone`). Покупка времени игроком на ПК без даты (`/sessions/quote`, `POST /sessions`) — `403 policyDenied birthDateRequired` в любой час. Агент (System.Text.Json, `UnmappedMemberHandling.Skip`) и Rust (serde без `deny_unknown_fields`) читают ответы 1.0.32 и новые поля будущих серверов; агент 1.0.31 с сервером 1.0.32 тоже (у него тот же Skip, `birthDate` он просто не передаёт). Ошибки были в шелле: (1) любой отказ `session.quote` показывался как «нет связи с сервером клуба» — теперь «примерно · нет связи» только при настоящем отсутствии связи (`agentOffline`, `serverUnavailable`, `timeout`, 5xx, `conflict offlineUnavailable`, старый агент), а ответ сервера с отказом показывается его текстом (`PriceView.refusal`, красным под ценой); (2) ошибка «Начать игру» уходила тостом под затемнение открытого окна (тосты `z-[90]` внутри экрана, окна — портал `z-[100]`) — теперь тосты рендерятся порталом в `body` над окнами (`z-[110]`), а окно выбора тарифа пишет причину отказа старта в себе самом; Мок шелла: `session.quote` проверяет те же правила покупки, что сервер (D-107/D-108). Тесты: сервер (`SignInCurfewTests`: вход без даты ночью проходит, несовершеннолетний ночью — `ageRestricted`, местное время клуба), агент (`ServerPayloadCompatTests`: вход/сеанс/цена/конфиг 1.0.32 и неизвестные поля), Rust (`User` с `birthDate` и неизвестными полями), шелл (юнит и e2e `birth-date.spec.ts`, в т. ч. что текст ошибки не закрыт окном). Заметка: строки итога в окне выбора тарифа съезжают на строку — окно будет убрано (решение владельца), здесь не правится. `server/contracts/openapi.*` не правится. |
| D-112 | Браузер всегда в режиме инкогнито (решение владельца: «Хром должен инкогнито, везде и всегда»: игроки сменяют друг друга, браузер не должен хранить историю, cookie и входы). Настройка владельца — «Экран игрока» → «Браузер на ПК»: `limits.browserIncognito` (вне контракта, по умолчанию вкл.; не булево — `400 limits.browserIncognito format`); смена поднимает `config_version` и шлёт `refreshConfig`. На ПК — `AgentServerConfig.games.browser.incognito` (вне контракта, `AgentConfig.GamesOf`; агент без этого ключа его не знает), в `agent.json` — `games.browser {incognito: true, verifyIntervalSec: 300}`. **Как.** Агент (служба, LocalSystem) пишет корпоративные политики браузеров в `HKLM\SOFTWARE\Policies` (64-битное представление) — они действуют, как бы браузер ни запустили (каталог, лаунчер игры, ссылка, ассоциация файла, любой процесс): Chrome (`Google\Chrome`) — `IncognitoModeAvailability = 2` (инкогнито принудительно, обычное окно не открыть), `ForceEphemeralProfiles = 1` (профиль стирается при закрытии — на случай обхода), `BrowserSignin = 0`, `SyncDisabled = 1`, `PasswordManagerEnabled = 0`, `BrowserAddPersonEnabled = 0`, `BrowserGuestModeEnabled = 0`; Edge (`Microsoft\Edge`) — `InPrivateModeAvailability = 2` и те же (`BrowserAddProfileEnabled = 0`); Яндекс Браузер (`YandexBrowser`, читает политики Chromium) — `IncognitoModeAvailability = 2`, `PasswordManagerEnabled = 0`, `SyncDisabled = 1` (по документации Яндекса, на ПК не проверено). Применяет при старте, после каждой смены настроек и раз в `verifyIntervalSec` (удалённое или изменённое значение пишется обратно; ошибка записи — в журнал, повтор в следующий раз); браузер из каталога («Приложения») ещё и запускается с `--incognito` (Edge — `--inprivate`). **Только своё.** Журнал записей `HKLM\SOFTWARE\ClubShell\BrowserPolicy` (значение `ключ\|имя` → `{wrote, prior}`): что агент записал и что было до него. Выключено (или правило убрано новой версией) — значение, в котором всё ещё записанное агентом, получает прежнее (или удаляется), изменённое кем-то после агента остаётся; значение, которое уже было нужным до агента (GPO клуба), не его и не удаляется; опустевшие ключи политик удаляются (не выше `SOFTWARE\Policies`). Остановка службы политики не снимает (браузер приватен и во время обновления агента). `uninstall.ps1` возвращает ровно записанное по журналу и удаляет журнал; `prepare-image.ps1` политики и журнал оставляет в образе (браузер клона приватен с первой загрузки, его агент дальше следует переключателю). По документации Google и Microsoft политики этого набора действуют и на ПК вне домена (они не из «чувствительных», которым нужен домен или облачное управление); на реальном ПК клуба не проверено. Мок-сервер — так же (`limits.browserIncognito`, `games.browser`). `server/contracts/openapi.*` не правится. |
| D-113 | Alt+Tab переключает окна (жалоба владельца: «Alt+Tab — не переключает»). **Почему не переключал.** Хук клавиатуры шелла (`WH_KEYBOARD_LL`) глотал Alt+Tab вне игры (`kiosk.blockAltTab`, `policy.explorer.disableAltTab`) — переключиться на программу из «Приложений» или вернуться в шелл можно было только док-панелью; в игре он пропускал Alt+Tab системе, но системный переключатель показывает все окна сеанса (Проводник, консоли, Диспетчер задач) — для киоска это дыра, а не переключение. **Решение — свой переключатель, не системный.** Тот же единственный хук (в шелле, в игре, на любом окне впереди; не в режиме разработчика и не на паузе админа) глотает `Alt+Tab` / `Alt+Shift+Tab` и сообщает шагом; пока Alt держат, ещё `Tab`, `←`/`→` двигают выбор, `Esc` отменяет, отпускание Alt (сама клавиша проходит — программа видела нажатие Alt) переключает. Список — шелл («Главный экран») и программы, которые показывает док (тот же фильтр `is_program_window`: видимые, не tool/no-activate/cloaked, без Explorer, рабочего стола, панели задач, Диспетчера задач, консолей и прочих системных; одно окно на процесс) в Z-порядке = порядок последнего использования; выбран следующий после окна впереди. Пока Alt держат — плашка со значками на родном оверлее (вид `switcher`, пассивный: `WS_EX_NOACTIVATE`, фокус у окна впереди, игра не теряет его до отпускания). Переключение: шелл — как «Назад в шелл» дока (фокус, конец передачи переднего плана, guard снова поднят); программа — как док (`hand_off_foreground`, восстановление свёрнутого, `AllowSetForegroundWindow` + `AttachThreadInput`/Alt-подход `force_foreground`), не вышло за 2 с — экран берёт шелл (вне игры). Чтобы отпущенный Alt не открыл меню программы, при открытии переключателя впрыскивается неназначенная клавиша `0xE8`. Без сеанса, в блокировке и под экраном блокировки — ничего (Alt+Tab проглочен). Полноэкранная игра при уходе сворачивается сама, как при системном Alt+Tab, и разворачивается при возврате; поверх настоящего эксклюзивного режима (DX9) плашку не видно, но переключение работает. Без изменений: `Win`, `Win+Tab`, `Ctrl+Alt+Tab`, `Alt+Esc`, `Ctrl+Esc`, `Ctrl+Shift+Esc`, `Alt+F4` в шелле — как были; HUD `Ctrl+Shift+H` и док (#34: вперёд, назад в шелл, закрыть, список запущенных) работают как прежде. Почему не системный Alt+Tab с фильтром: чужим окнам `WS_EX_TOOLWINDOW` не поставить, а Explorer на киоске может не быть оболочкой. Тесты: Rust — разбор клавиш (`switch_key`), фильтр хука в шелле и в игре, список и порядок (`switch_list`, `SwitchState`); шелл — разбор плашки (`switcherModel`), e2e `alt-tab.spec.ts`. На реальном Windows не проверено: впрыск `0xE8`, вывод вперёд из игры в эксклюзивном режиме, оверлей поверх игр. |
| D-114 | Настройки игрока в аккаунте: шелл и игры (жалоба владельца на 1.0.32: «сохранение аккаунтов не работает»). **Почему не работало:** (1) настройки игр — сервер отвечал `501` на `GET/PUT /users/{id}/game-settings/{gameId}` и `…/upload-target` (агент молча глотал ошибку), а `GET /games` не отдавал агенту `settingsPaths` («never leaves the server»), так что `PlayerSettingsSync` ни разу ничего не сохранил; админка прямо писала «перенос пока не работает»; (2) загрузка шла только после выхода из игры, после 15–60 с ожидания преемника процесса, и сброс профиля киоска её не ждал — файлы стирались раньше; (3) шелл: если при входе префы не прочитались (офлайн-вход, сбой сервера), повтор был только при следующем изменении игрока, а выход в онлайн того же игрока игнорировался — сохранённая тема/язык не приходили; мышь (скорость, точность, двойной щелчок) вообще не хранилась, а в конце сеанса откатывалась к клубной. **Решение.** Сервер: `M0033` — `player_game_settings (user_id, game_id, bytes, sha256, size_bytes, captured_at, updated_at, pc_id)` и одноразовые ссылки `player_game_setting_links` (хэш токена, 10 мин); `POST …/upload-target` → `PUT /api/v1/player-settings/upload/{token}` → `PUT …/{gameId}` (sha и размер сверяются), `GET …/{gameId}` → 204 или bundle со ссылкой `GET /api/v1/player-settings/download/{token}`; список и `DELETE` — игроку. Доступ ПК — только к игроку с сеансом на этом ПК сейчас или за 6 ч (`403 noSession`), гостю — `403 guest`. Лимиты `PlayerSettings:MaxBundleBytes` 8 МБ на игру, `MaxTotalBytes` 64 МБ на игрока (`400 sizeBytes quota`). Конфликт: побеждает самый поздний снимок (`captured_at` = выдача upload-target), поздний повтор старого снимка не перезаписывает. `GET /games` отдаёт агенту `settingsPaths`: список владельца, иначе шаблон (`Games/SettingsPresets.cs`, по launcher + app id; `settings_paths = '{}'` — владелец выбрал «не переносить», `NULL` — шаблон; `PATCH /admin/games/{id} {resetToPreset:true}`; `GET /admin/games/settings-presets`), в ETag — версия шаблонов. Агент (`PlayerSettingsSync`): восстановление перед запуском игры (снимок клубных файлов, маркер `laid-out-<game>.json` чей это), сохранение при выходе из игры, каждые `games.playerSettings.uploadIntervalSec` (300 с) во время игры — только если изменилось, и финальное в конце сеанса/выходе (`IPlayerSettingsFlush` через `PlayerSavesService.BeginRelease`/`WaitReleasedAsync` — сброс профиля и перезагрузка ждут; ждёт закрытия игр до `flushWaitSec` 90 с); затем клубные файлы возвращаются. Неотправленное — в `outbox`, повтор до `outboxMaxAgeHours` (24 ч) и используется при следующем входе на этом ПК; после рестарта агента маркеры дочищаются. Гостю — только откат, без загрузки. Токены путей: `%LOCALAPPDATA%`, `%APPDATA%`, `%USERPROFILE%`, `%DOCUMENTS%`, `%SAVEDGAMES%`, `{installPath}`, `{steamPath}` (настроенный/HKLM Steam, не HKCU игрока) и один сегмент `*` (аккаунт Steam: упаковывается последний игравший, восстанавливается во все). Скачивание — перед запуском каждой игры (а не всех при входе: иначе пришлось бы раскладывать и откатывать файлы игр, которые игрок не запускал). **Безопасность: файлы входа лаунчеров не переносятся никогда** — ПК общие, копия чужого входа залогинила бы следующего игрока в чужой аккаунт: `GameSettingsPaths.HoldsCredentials` (Steam `config/`, `loginusers.vdf`, `ssfn*`, `%LOCALAPPDATA%\Steam`, Riot Client, `RiotGamesPrivateSettings`, EpicGamesLauncher, Battle.net, EA Desktop, Origin, Ubisoft Game Launcher, Minecraft `launcher_accounts*`/`launcher_msa_credentials*`/`launcher_profiles`, TLauncher, cookies/token/credentials) — владельцу `400 credentials`, агент такие файлы не пакует и не распаковывает, сервер не отдаёт такие пути; голый токен (`%APPDATA%`) — `400 tooBroad`. Шелл: префы аккаунта перечитываются при выходе входа в онлайн и каждые 30 с до успеха, неудачное сохранение повторяется; мышь в `UserPrefs.mouse` (`PlayerMouse`), `settings.set {mouse}` (только участник), шелл применяет её `pc_mouse_set` при входе. Новое IPC-событие `sync.status` (`PlayerSyncStatus {kind: prefs\|gameSettings, state: saved\|failed\|tooLarge\|restored}`): в карточке темы «Настройки сохранены в аккаунте · ЧЧ:ММ», тосты «Настройки {игры} сохранены» (после закрытия игры), «…пока не сохранены» (раз), «…слишком большие», «Ваши настройки … загружены». Шаблоны (не проверены на реальном ПК клуба: CS2/Dota 2 `userdata\*`, THE FINALS, Warzone, FC 24; Valorant и LoL — настройки в аккаунте Riot, путей нет): см. `SettingsPresets.cs`. `server/contracts/openapi.*` не правится. |
| D-115 | Оплата по факту при входе, без выбора тарифа (решение владельца, 1.0.32: «убрать окно „Выберите тариф“ совсем»). Игрок входит на ПК и сразу играет: шелл сам открывает **свою оплату по факту** игрока (`session.start {prepaid: false}` → `POST /sessions`, `origin = kiosk`) — новой биллинговой ветки нет, это прежняя постоплата игрока с потолком «баланс + бонусы + лимит долга ПК (0)»: первая минута должна быть по карману (иначе `402`), тик `SessionTickWorker` закрывает сеанс на границе минуты, которую деньги уже не оплатят (D-10), предупреждения 10/7/5 по деньгам (D-109), бонусный счёт платит первым (D-106). Тариф — самый дешёвый почасовой, действующий сейчас в зоне ПК (пакеты — никогда), т. е. цена зоны ПК. Выход игрока («Завершить и выйти» в строке состояния, `auth.logout`) завершает сеанс, сервер списывает `quote_frozen(ceil(used/60))` — ровно сыгранные минуты; экран входа показывает «Вы играли … · Списано …». Правило D-89 не меняется: постоплату **кассы** (`payAtDesk`) игрок не завершает, а свою оплату по факту — завершает (это единственный способ перестать платить). **Экран входа** (в карточке, не модальное окно): «Запускаем игру…» → главная; нет денег на минуту — «Пополните баланс на кассе» с «Выйти», и как только деньги приходят (`wallet.updated`), игра начинается сама (то же после отсечки по деньгам); после того как время вышло или сеанс завершён при деньгах на счёте — сама не начинается, «Сеанс завершён · Играть дальше / Выйти»; любой отказ старта виден там же — текст по коду и строка сервера `code · reason: message`, «Повторить» (отображение ошибок — свой маленький помощник `startErrorLines`, общий `errorText` не трогается). Гость — по-прежнему на кассу (`postpaidNotAllowed`). **Касса**: место с предоплатой или пакетом работает как раньше — игрок входит в уже открытый сеанс, оплата по факту поверх не открывается; касса по-прежнему продаёт время и пакеты. Кошелёк: «Тарифы» остаются прайсом и продлением предоплаты кассы, своей покупки времени (и пакета) из кошелька во время оплаты по факту нет — окно выбора тарифа не возвращается. **Строка состояния**: «Оплата по факту · 15 000 сум/час», «Хватит на ≈ 3 ч 22 мин» ((баланс + бонусы − стоимость сеанса) по цене часа из `session.quote`; на экранах уже 1600 px — только ставка), рядом «Использовано» и «К оплате». **Офлайн**: агент своей оплаты по факту без сервера не открывает (`409 conflict offlineUnavailable`, как и раньше — лимит долга знает только сервер); экран входа говорит «Нет связи с сервером клуба» и запускает игру сам, когда связь вернётся (повтор каждые 20 с, пока ссылка «в сети»). Настройку «Покупать время заранее» не вводили: владелец просил убрать окно совсем — `StartSessionModal`/`MemberTariffPicker` удалены. Шелл: `lib/autoStart.ts` (правила, юнит-тесты), `screens/Lock/PayAsYouGo.tsx`, `screens/Desktop/PayAsYouGoMeter.tsx`; мок шелла — `?money=none`, `simulate.playedSeconds`, отсечка по деньгам в тике; e2e `pay-as-you-go.spec.ts`. Сервер и `server/contracts/openapi.*` не менялись (кроме D-107 выше). |
| D-116 | Полный отчёт смены (решение владельца: «если нажать на закрытую смену, полная информация должна выходить — касса, наличные, бар, кому сколько закинули, возвраты — абсолютно всё»). `GET /admin/shift/{shiftId}/report` (вне контракта, только чтение, новых денежных правил нет): доступ — как у ленты (D-43): кассир — открытая и последняя закрытая смена (иначе `403 ownerOnly`), владелец — любая; `404 shift`, `400 shiftId format`. Ответ: `shift`; `totals` — Z, сохранённый при закрытии, или живой X открытой; `expectedCash` (сохранённый, иначе сейчас), `difference` = посчитано − ожидалось (null, пока открыта). Из журнала смены (`audit_entries.shift_id`), по времени: `topUps` — каждое пополнение кассы с клиентом (и логином), способом, начисленным бонусом (D-106), кассиром, `purpose` (`topUp`, `session` — оплата места, `debt`, `correction` — верная сумма исправления D-91, `api`), `cancelled`; `refunds` — возврат неиспользованного времени при завершении с кассы (на баланс), отмена пополнения (способ, бонус, на что исправлено, причина), аннулирование бара (способ продажи, причина), выдача гостю; `sessions` — посадки, продления, завершения, пересадки, постоплата, пакеты, гости/клиенты и деньги за время из Z (`charged`, `refunded`, `net`, `bonusSpent`); `bar` — продажи и аннулирования (число, сумма), товары проданных и не аннулированных продаж по названию; `writeOffs` — списания долгов в смене; `ownerOps` (только владельцу) — собственные операции владельца за часы смены (D-101: ни в какую смену не входят) — сколько, пополнения минус отмены, бар минус аннулирования, выдачи; `operations` — строки ленты всей смены от старых к новым (до 5000). MockServer повторяет. Касса: отчёт открывается строкой «Закрытие смены»/«Открытие смены» любой ленты, кнопкой «Отчёт смены» рядом с выбором смены, «Отчёт» в истории смен и из только что снятого Z; печать X/Z (закрытой — «Копия») и CSV. Строки ленты больше не обрезаются на телефоне (переносятся), а нажатие раскрывает операцию целиком. |
| D-117 | «Игра запускается, но выходит ошибка» (GTA V после обновления до 1.0.32; общее для лаунчеров, которые запускают игру и закрываются: Rockstar — `PlayGTAV.exe` → `GTAVLauncher.exe` → `GTA5.exe`, RDR2, Ubisoft, EA, Battle.net). Точная причина без текста ошибки и журнала ПК не установлена; изменения — защитные и диагностические. **Job игры.** Кроме «не убивать при закрытии» (D-99) — `JOB_OBJECT_LIMIT_BREAKAWAY_OK`: процесс игры, создающий дочерний с `CREATE_BREAKAWAY_FROM_JOB` (лаунчер — саму игру, crash-репортер), получает его вне job, а не `ERROR_ACCESS_DENIED` (лаунчер показывал ошибку и выходил). Без запроса дочерние процессы остаются в job (`SILENT_BREAKAWAY_OK` не ставится). **Передача от лаунчера.** Если в job после выхода лаунчера не осталось ничего и процесса по именам игры нет, преемник — дочерний процесс вышедшего (по `ParentPid`, та же сессия, запущен после старта игры, не хелпер), он помещается в job; в job выбирается не хелпер (crash handler, `conhost`, `WerFault`, `SocialClubHelper`, установщики), если есть другой. **Журнал процессов.** Первые 2 мин трекер раз в секунду смотрит job игры: каждый новый процесс (имя, pid, родитель) и его код выхода — в лог агента; код выхода пишется как NTSTATUS (`0xC0000135`) с расшифровкой (`ExitCodes`: нет DLL, access violation, fail-fast, .NET…). Игра, закончившаяся (не убитая агентом) менее чем через 2 мин после старта, — предупреждение в логе одной строкой: все её процессы, их родители и коды. Запуск: кроме командной строки и рабочей папки — токен (свой токен игрока / повышенный игрока / LocalSystem) и окружение (`USERNAME USERPROFILE APPDATA LOCALAPPDATA TEMP TMP SystemRoot`, длина `PATH`, `__COMPAT_LAYER`); запуск «с правами администратора» на ПК, где игрок не администратор (LocalSystem), — отдельное предупреждение: «Документы», AppData и HKCU — профиля системы, лаунчеры с аккаунтом так не работают. **Игроку.** `exited` менее чем через 120 с после `running` — не «GTA V закрыта», а предупреждение «GTA V закрылась через N с после запуска» + код ошибки и просьба сфотографировать ошибку и позвать администратора (RU/UZ/EN). **Кассе/владельцу.** Карточка игры в каталоге (вне контракта): `earlyExit {pc, at, playedSec, exitCode}` — последний отчёт о выходе с ПК (`launch_reports`, `phase = exit`) после сохранения карточки, за 14 дней, если игра проработала меньше 120 с; следующая нормальная игра или сохранение карточки снимает отметку. В карточке — где и когда, код, что попросить (фото ошибки, `C:\ProgramData\ClubShell\logs\agent-ГГГГММДД.json`) и подсказка про «Процессы игры»; в списке — «Закрылась сразу после запуска». Под «Запускать с правами администратора» — предупреждение про SYSTEM. Что прислать: журнал агента `C:\ProgramData\ClubShell\logs\agent-ГГГГММДД.json` за день сбоя (строки `Launched pid`, `token:`, `started in the game's job`, `exited with code`, `ended … after its start`), журнал шелла `C:\ProgramData\ClubShell\logs\shell.ГГГГ-ММ-ДД.log`, фото ошибки, «Журнал Windows → Приложение» (Application Error / Windows Error Reporting по `GTA5.exe`), скриншот карточки игры (путь, аргументы, флаги прав), логи Rockstar (`Документы\Rockstar Games\Social Club\*.log`, `%LOCALAPPDATA%\Rockstar Games\Launcher\launcher.log`). `server/contracts/openapi.*` не правится. |
| D-118 | «Компы часто отключаются от сети» (≈60 ПК, сервер на Railway, 1.0.32→1.0.33): на экране ПК «нет связи», игрок не может войти или начать время. Сеть клуба при этом работает; причина — связь агент↔сервер и то, как её обрыв доходит до игрока. Найдено и исправлено: **(1) мгновенный «офлайн».** Любой обрыв WebSocket (в т.ч. плановая смена сокета под новый токен — каждый ПК раз в ~58 мин, закрытие соединения прокси Railway, редеплой сервера) сразу переводил ПК в offline: шелл показывал «Сервер недоступен…», вход шёл из кэша без серверного токена, а оплата по факту отказывала «Нет связи с сервером клуба». Теперь `ServerConnection.OfflineGrace` = 20 с: обрыв, после которого сокет вернулся за 20 с, игрок не видит, REST-вызовы в это время идут как обычно (и сами уходят в свои офлайн-ветки, если не прошли); `sys.connectivity` offline — только после 20 с, `since` — момент обрыва. **(2) Circuit breaker после возврата сервера.** Пайплайн Polly открывал breaker после серии сбоев (в т.ч. от своих же ретраев одного heartbeat во время редеплоя) на `circuitBreaker.openSec` (30 с): сокет уже снова online, а вход и старт времени ещё до 30 с падали мгновенно → «нет связи». Теперь `ServerCircuit` (manual control) закрывается на каждом переподключении WebSocket; `429` ретраится по `Retry-After`, но breaker не открывает (Railway edge изредка отвечает 429). **(3) Переподключение.** Backoff WebSocket 1 с → full jitter до 10 с (было до 60 с: после редеплоя ПК ждали до минуты); таймаут handshake 15 с (без него connect к прокси, у которого бэкенд перезапускается, мог висеть минутами); `ReceiveTimeout` 75 → 50 с (две пропущенные ping сервера). REST: `PooledConnectionIdleTimeout` 30 с — меньше keep-alive прокси Railway (60 с), иначе запрос уходил в соединение, которое прокси как раз закрывал. Heartbeat ±10 % jitter. Лог попыток — стек на 1-й и каждой 20-й, иначе одна строка. **(4) Сервер.** Ack и события из сокета пишутся в БД отдельным циклом на соединение (очередь 256, порядок сохраняется, при закрытии дописывается): медленная БД больше не задерживает чтение pong; `PongTimeoutSec` 10 → 20, и любой кадр от агента после ping тоже считается ответом. `HubLock` ждёт блокировку до `Realtime:HubLockWaitSec` (90 с), а не падает сразу, пока заменяемый экземпляр ещё её держит. Пул Npgsql по умолчанию `Maximum Pool Size=40`, `Keepalive=30` (если в строке подключения не задано): стандартные 100 = весь `max_connections` маленького Railway Postgres. Порядок команд — `(created_at, seq)` (M0034, identity): `uuidv7()` монотонен только внутри одного backend, две команды одной миллисекунды через разные соединения уходили наоборот (это и был падавший `A_live_command_waits_for_the_backlog_of_a_new_connection`). Rate limiting ASP.NET на агентские маршруты нет (per-IP лимиты только на PIN кассы/промокоды/саморегистрацию), т.е. 60 ПК за одним NAT не упираются в лимит сервера. **(5) Шелл.** Обрыв pipe шелл↔агент показывается («Служба клуба отключена», «Служба клуба офлайн» на экране входа) только после 15 с (`AGENT_LINK_GRACE_MS`), перезагрузка состояния после реконнекта — как раньше, на каждом. Оплата по факту: отказ «offline», пока связь числится online, сначала тихо повторяется 2 раза через 3 с («Запускаем…»), и только потом «Нет связи с сервером клуба». Экран входа по-прежнему различает «служба клуба» и «сервер клуба». **(6) Диагностика.** Агент закрывает сокет с описанием `refresh` (новый токен), `reconnect` или `receiveTimeout` — сервер не пишет на них goodbye; при остановке — как раньше (`closing`/`reboot`/`shutdown`). Агент логирует каждый обрыв (сколько был подключён, причина, close status), «Server link back after … (N failed attempts; it dropped: …)», переход в offline после grace; в handshake шлёт `X-ClubShell-Link: down=мс;attempts=N;reason=…`. Сервер логирует каждое закрытие («Agent … disconnected after …: server|agent|network причина (status)») и каждое внеплановое пишет в `telemetry_events kind=linkDrop` (`by`, `reason`: `pongTimeout`, `connectionLost`, `replaced`, `receiveTimeout`, `tokenExpired`, `tooBig`; `status`, `upSec`, плюс `agent` — отчёт агента со следующего подключения); рестарт сервера, остановка/перезагрузка ПК и смена сокета под токен не считаются. «Состояние ПК» — колонка «Связь за сутки»: обрывов за 24 ч, сколько раз был офлайн (`pcOffline`), последний — когда и почему (отчёт агента — по наведению); в ответе `adminHealth` — поле `link` вне контракта, как `gamesVolume`. Soak-тест `LinkSoakTests`: 60 агентов (настоящие `RealtimeClient`/`Reconnector`/`ServerClient`) за одним TCP-relay; relay рвёт все соединения и 10 с отказывает (как прокси при редеплое) — все 60 снова на сокете ≤ 20 с (на машине разработчика ~10–15 с), heartbeat проходит сразу после реконнекта, у каждого ПК ровно один `linkDrop` с отчётом агента. Не проверено на Windows: grace в `ServerConnection` и реальный pipe шелла. Владельцу/админу Railway: см. отчёт (лимит соединений Postgres, логи `disconnected after`, `linkDrop`). `server/contracts/openapi.*` не правится. |
| D-119 | Обновление службы клуба больше не оставляет ПК без службы (баг владельца: «Обновить все ПК» с 1.0.32 на 1.0.33 — на каждом ПК «Ошибка обновления», «Служба клуба отключена», карточка «Обновление готово — Служба клуба 1.0.33»). **Почему.** В 1.0.33 ни установщик, ни обновлятор не менялись (`git diff fa6dab7..80db846` по `installer/`, `tools/scripts/package.ps1`, `.github/workflows/release.yml`, `src/ClubShell.Core/Updates/`): на ПК работал обновлятор 1.0.32. Помощник `ClubShell.Updater.exe`, которого он искал рядом с агентом, никогда не собирался, поэтому агент запускал `msiexec /i … /qn` сам, дочерним процессом той самой службы, которую MSI останавливает и при major upgrade удаляет и создаёт заново. Когда установка падала (вероятнее всего — ожидание остановки старой службы: у `ServiceControl Stop Wait=yes` старого MSI только 30 с, у хоста агента столько же на остановку; ошибка 1921 → 1603 → откат, как уже было с 1920 на запуске, см. `Service.wxs`; подтвердить по `logs\update-agent-1.0.33.log`), Windows Installer откатывал версию, а службу никто не запускал: MSI остановил её штатно (код 0 — восстановление SCM, `failureflag 1`, не срабатывает). Шелл 1.0.33 (zip применился первым) терял канал — «Служба клуба отключена»; карточка «Обновление готово» оставалась, и нажатие «Установить» без агента давало «Ошибка обновления … Персонал уведомлён». Разнобой версий шелла и агента ни при чём: IPC совместим (протокол 1, новые поля необязательные, обе стороны пропускают незнакомые). **Что сделано.** (1) Агент с 1.0.34 ставит своё обновление вне службы: копия `ClubShellAgent.exe` в `pending-update\runner\`, задание `pending-update\agent-update-job.json`, разовая задача планировщика `\ClubShell\AgentUpdate` (SYSTEM), режим `--run-update` (`AgentUpdateRunner`): остановка службы с ожиданием до 3 мин (зависшую — завершить), `msiexec … MSIRESTARTMANAGERCONTROL=Disable` с повтором при 1618, затем в любом случае — зарегистрировать службу, если откат её убрал, `start= auto`, запустить и дождаться; итог в `pending-update\agent-update-result.json`, агент при старте пишет его в журнал и в причину неудачи. (2) Сервер не шлёт пакет агента агентам до 1.0.34 (`SelfUpdateMinAgent = 1.0.34-0`): «Обновить все ПК» отправляет им только шелл, в ответе `agentManual: true` (или `manual`), консоль пишет «на N ПК службу клуба нужно один раз обновить вручную: recover-agent.ps1 от администратора»; `{forceAgent: true}` — отправить всё равно; `getUpdateManifest` отвечает `204` на агент для таких версий (ночное автообновление их тоже не трогает). (3) Шелл: после переподключения агента устаревшая карточка обновления агента убирается; ответ `agentOffline` на «Установить» для агента — «Служба клуба перезапускается для обновления», а не «Ошибка обновления». (4) `tools/scripts/recover-agent.ps1` от администратора: архив диагностики на рабочем столе, с `-MsiPath` — ручная установка тем же безопасным способом, и всегда — служба зарегистрирована, автозапуск, запущена. **Дополнение: «некоторые компы как администратор включились».** Установщик режим киоска при обновлении не снимает: `CA_UninstallCleanup` (uninstall.ps1: explorer вместо оболочки, сброс автовхода) — только `REMOVE~="ALL" AND NOT UPGRADINGPRODUCTCODE`, с самой первой версии `Product.wxs`; удаление старого продукта внутри major upgrade и его откат его не запускают. Киоск держит сам агент: оболочка — в кусте учётной записи киоска (не общая, у администраторов explorer), автовход с паролем, который знает только агент. Пока службы нет, держать некому: профиль, сброшенный в конце сеанса (обновление ставится как раз после сеанса), создаётся заново из Default без оболочки — вход в обычный рабочий стол Windows; а если служба остановилась посреди входа техника (`ClubTech`, администратор), автовход остаётся на нём — ПК входит в администратора. Что сделано: (5) `KioskSelfHeal` при каждом старте агента записывает в журнал, что с киоском не так (автовход не на киоске / выключен / без ForceAutoLogon, на консоли не киоск, в сеансе киоска explorer), после применения политики закрывает рабочий стол киоска (политика заново в его куст, explorer закрыт, сторож запускает шелл) и, если киоск ещё не вошёл, 10 мин ждёт его входа и делает то же; администратор на консоли только называется, не выводится. (6) Обновление агента не ставится, пока идёт сброс профиля киоска (`IUpdateBlocker`, запоминается как запрос — цикл применит его после сброса). (7) `Product.wxs`: `CA_UninstallCleanupRollback` — при откате настоящего удаления служба запускается (и сама возвращает киоск); обновление по-прежнему ничего не снимает. (8) `recover-agent.ps1` шаг 4: учётная запись киоска включена и не администратор, оболочка киоска в его кусте (загружает NTUSER.DAT, если киоск не вошёл), автовход на киоск (AutoAdminLogon, ForceAutoLogon, без AutoLogonCount и пароля открытым текстом; при смене учётной записи служба перезапускается и сама пишет пароль), общая оболочка explorer.exe, кто сейчас на консоли — печатает «Исправлено» / «Найдено», затем перезагрузка. Не проверено на Windows (нет машины): задача планировщика, `--run-update` на реальном MSI, сборка WiX, `KioskSelfHeal` и шаг 4 скрипта на живом ПК. `server/contracts/openapi.*` не правится. |
| D-120 | Светло-серый экран при запуске «Dota 1» (Warcraft III: The Frozen Throne, 1.0.33; два Alt+Tab — игра появляется и работает). **Причина (по коду, на ПК не подтверждена журналом).** Игра запущена и рисует в Direct3D 8/9 эксклюзивном полноэкранном режиме (800×600), но не владеет передним планом: окно D3D в топмост-слое закрывает экран, устройство «потеряно», пока окно не активируют, — видно только незакрашенное окно (светло-серое). Передний план остался у шелла: разрешение `AllowSetForegroundWindow` пропадает при следующем вводе игрока (движение мыши во время загрузки), а шелл выводил вперёд только окно **того pid**, о котором сообщил агент. При запуске через лаунчер (`Frozen Throne.exe`/`Warcraft III.exe`/загрузчик iCCup → дочерний `war3.exe`) это pid лаунчера: агент сообщает `war3.exe` преемником только после выхода лаунчера (D-117), а загрузчик, который остаётся, — никогда; окно `war3.exe` шелл не искал. Кроме того, одноразовое ожидание (30 с) заканчивалось, как только окно один раз вышло вперёд, а возврат фокуса при получении шеллом фокуса (SHELL_CHANGES 81) отменялся любым вводом за последнюю секунду. Оверлеи (в т. ч. новый `switcher`) при запуске не показываются и причиной не являются; впрыск `0xE8` — только при открытии переключателя. **Решение (шелл).** (1) «Семья» игры — pid от агента и все его потомки (`CreateToolhelp32Snapshot`, 4 поколения): окно `war3.exe` — окно игры ещё до сообщения агента; найденный потомок попадает в список разрешённых. (2) **Сторож игры** (`front::spawn_watch`, раз в 500 мс, пока идёт игра): если передний план у шелла/ни у кого/у свёрнутого окна, а окно семьи видно, — делает то, что делали два Alt+Tab: окно, закрывающее основной монитор поверх шелла, — шелл на передний план (игра видит деактивацию и сворачивается), 350 мс, затем игра восстанавливается и активируется (сбрасывает устройство и рисует); иначе — просто вывод вперёд, при неудаче — то же двойное переключение. Любое окно игры — в первые 20 с после `running` (и преемника) и после смены режима экрана во время игры; закрывающее экран — всегда (игрок видит игру и не может ей пользоваться). Не трогает: блокировку, HUD, открытый Alt+Tab, другую программу впереди (игрок ушёл туда сам), шелл, выбранный игроком (Alt+Tab на «Главный экран», «Назад в шелл» HUD; закрывающую экран игру — через 5 с, чтобы она успела свернуться). Не больше 5 попыток раз в 2 с до возвращения игры. В период «оседания» ввод игрока больше не считается выбором шелла. (3) Пассивные тосты (предупреждение о времени, сообщение кассы, реклама) не показываются, пока Direct3D-игра владеет экраном (`SHQueryUserNotificationState = QUNS_RUNNING_D3D_FULL_SCREEN`): там окно не видно или выбивает игру из режима; звук остаётся, индикатор удалённого управления показывается всегда. (4) Диагностика в журнале шелла: «screen during the game» / «window on the screen» — передний план, D3D-эксклюзив, монитор, все видимые окна шелла и семьи игры (Z, rect, topmost, свёрнуто) через 5 с после `running`, при смене режима экрана, когда игра не впереди и после каждой попытки сторожа; «game watch: …» — решения сторожа. **Переключатели владельца** (`shell.json`, раздел `kiosk`): `gameFrontWatch` (true) — выключить сторожа, `toastsOverExclusiveFullscreen` (false) — тосты и поверх эксклюзивного режима. Отдельная галочка «Без оверлея» в карточке игры не добавлена: нужно поле в контракте каталога. **Обход до обновления:** в карточке игры путь прямо к `war3.exe` (не к `Frozen Throne.exe`) и «Процессы игры» `war3`; аргумент `-window` (оконный режим без смены разрешения) или `-opengl`; на ПК — два Alt+Tab. Тесты: Rust — `judge`/`should_recover` (серый экран, окно под шеллом, другая программа, свёрнутые/скрытые окна, дочерний процесс лаунчера), `descendants`. На реальном Windows не проверено: всё поведение сторожа, `SHQueryUserNotificationState`, двойное переключение для WC3/CS 1.6/GTA SA. Что прислать, если не помогло: `C:\ProgramData\ClubShell\logs\shell.ГГГГ-ММ-ДД.log` (строки `game watch`, `screen during the game`, `window on the screen`) и журнал агента за день. `server/contracts/openapi.*` не правится. |
| D-121 | Инцидент 2026-11-28 23:31 UTC (04:31 Ташкент, окно ночных обновлений; сервер 1.0.33): несколько запросов за одну минуту упали по таймауту команды 30 с (`Exception while reading from stream` / `Timeout during reading attempt`) — `POST /games/{id}/launch-report`, `POST /auth/guest`; в логе Postgres в 23:31:49–50 — пачка `canceling statement due to user request` у `UPDATE staff_tokens … SET last_used_at` (касание токена персонала). **Причины по коду (по убыванию).** (1) Горячая строка: каждый запрос кассы писал строку своего токена; консоль шлёт десяток запросов разом — они вставали в очередь на блокировку одной строки, и любая заминка головного (медленный commit/WAL, IO базы) держала все — каждый со своим соединением пула (40) — все 30 с; ожидание блокировки ничем не ограничивалось. Это единственный отменённый запрос в логе, все в одну секунду. (2) Общая заминка записи в базе (диск/CPU/WAL маленького Postgres Railway): вход гостя ставит `lock_timeout 10s` в своей транзакции, а упал по 30 с — значит, ждал не строку/advisory-блокировку в транзакции, а commit (сброс WAL) или чтение вне её; launch-report — тоже запись. Нагрузка окна 04:00–07:00: ПК после обновления перерегистрируются (каждая регистрация — `clubs FOR UPDATE`, без `lock_timeout`), переподключают WS, шлют телеметрию. Обслуживание раз в 10 мин удаляло старые строки одной многооператорной командой — одна неявная транзакция, `pc_metrics` по `at` и `telemetry_events` по `received_at` без индекса: полное чтение обеих таблиц. (3) `clubs FOR UPDATE` раз в минуту (`ClubTickWorker`, баннеры) и при регистрации без `lock_timeout`: FOR UPDATE конфликтует с KEY SHARE внешних ключей любой вставки, ссылающейся на клуб, а ждущий FOR UPDATE ставит в очередь за собой более слабые. (4) Два экземпляра на одной базе (в Railway два окружения деплоят репозиторий): `CSHub` не даёт второму стартовать, но держащее соединение никто не проверял — порванное соединение теряет блокировку молча, и второй (в цикле перезапусков) мог стартовать рядом с первым: два хаба, сиды при старте (`clubs FOR UPDATE` всех клубов), воркеры второго в блокирующем `pg_advisory_lock` с таймаутом 30 с. Подтвердить по логам обоих окружений за 23:29–23:32 («CSHub lock», «Another server instance»). **Что сделано.** (а) Касание токена: проверка — чтение (`SELECT … last_used_at <= now − 60 s AS stale`); запись не чаще раза в минуту, отдельной транзакцией `lock_timeout 1s`, `statement_timeout 2s`, `synchronous_commit off`, строка — `FOR NO KEY UPDATE SKIP LOCKED`; ошибка касания только в Debug. Скольжение токена игрока на heartbeat — так же (раз в минуту, `SKIP LOCKED`). (б) Каждому соединению пула — `lock_timeout=5s`, `statement_timeout=25s` (startup `Options`, `Database:*`; `SET LOCAL` транзакций важнее), `Application Name = clubshell/<окружение:сервис>/<деплой>`; миграции — `lock_timeout 15s` без `statement_timeout`, до 5 попыток. `55P03`/`57014`/таймаут команды → `503 serverUnavailable {reason: database}`, `Retry-After: 2` (контракт не меняется, агенты повторяют, мок не затронут). (в) Диагностика: при таком 503 или сбое тика (не чаще раза в 30 с) — `Database stall (…) at …`: все ждущие backend'ы с блокирующими (`pg_blocking_pids`: `application_name`, состояние, возраст транзакции, запрос) и транзакции старше 5 с, отдельным непуловым соединением с таймаутом 5 с. (г) Воркеры: `WorkerLock` — свой advisory-lock через `pg_try_advisory_lock` на каждом проходе (не блокирующий), только пока экземпляр держит `CSHub`; держащие соединения проверяются (`CSHub` — каждые 10 с: потеряно → воркеры на паузе, блокировка берётся снова, взял другой → Critical с тем, кто держит, и остановка приложения); раз в минуту предупреждение о чужом `clubshell/…` в `pg_stat_activity`; ожидающий старт пишет, кто держит `CSHub`. Трейлеры и импорт с GitHub — тоже только у лидера. Тик сеансов — `lock_timeout 2s` (держит до 100 сеансов, следующий тик через секунду). Минута клуба читает хэш баннеров без блокировки, `FOR UPDATE` (2 с) — только при изменении. Обслуживание — каждая таблица отдельно, пачками по 5000 (`ctid … FOR UPDATE SKIP LOCKED`), без общей транзакции, ошибка одной таблицы не останавливает остальные; сверка кошельков — своя транзакция с `statement_timeout 10min`. M0035: `CREATE INDEX CONCURRENTLY` `pc_metrics (at)`, `telemetry_events (received_at)`. (д) launch-report — транзакция `lock_timeout 2s`, `statement_timeout 5s`, `synchronous_commit off`; застрявший — 503, агент кладёт отчёт в outbox и повторяет (дедуп по ключу); телеметрия — `lock_timeout 2s`, `statement_timeout 10s`. Админу Postgres: `log_lock_waits = on`, `deadlock_timeout = 1s`, `idle_in_transaction_session_timeout = 60s`, `log_min_duration_statement = 2s`, запросы к `pg_stat_activity` — server/README «Зависания базы и блокировки». Тесты `LockStallTests`: касание не чаще раза в минуту; строка токена под чужим `FOR UPDATE` не задерживает запрос; ожидание дольше `lock_timeout` — 503 и диагностика видит блокирующего; настройки доходят до сессии; два «хоста»: воркер только у лидера, после обрыва соединения лидера блокировку берёт второй, первый — `Lost`, воркер переходит. `server/contracts/openapi.*` не правится. |
| D-122 | Просьба владельца «Добавь в новую версию автоочищение — старые процессы, файловые пакеты, в общем старая версия»: после обновлений на ПК копились пакеты всех версий (`cache\updates`, `pending-update\<component>`), копия агента для обновления (`pending-update\runner`, ~80 МБ) и одноразовая задача `\ClubShell\AgentUpdate`, журналы установщика и дампы; удалялись только скачанные пакеты старше 7 дней. **Решение.** Агент (`UpdateCleanup` в Core, `UpdateCleanupService`): через 2 мин после каждого старта (значит, и после обновления агента — результат раннера уже прочитан), через минуту после обновления шелла, после конца сеанса, если процессы были отложены, и раз в сутки. Процессы (не при открытом сеансе): только по пути образа внутри папок ClubShell и только `ClubShellAgent.exe`/`clubshell-shell.exe`/`ClubShell.Updater.exe` со старого пути, копия раннера и старый помощник через час без идущего обновления, установленный шелл в чужой (не киоска) сессии через 10 мин, `msedgewebview2.exe` с `--webview-exe-name=clubshell-shell.exe` без родителя через 2 мин (с детьми); никогда — сам агент, агент по своему пути (CLI), отслеживаемый шелл и шелл в сессии киоска, игры и всё, что они запустили, процесс без пути или времени старта; завершение только если pid всё ещё тот же (время старта). Задача и `runner\` — когда нет задания моложе 2 ч, маркера отката агента и живого раннера. Пакеты версий ≤ текущей, `.tmp` старше 2 дней, не поставленные новые старше 7 дней; поставленный и устанавливаемый пакет не трогаются, лишние поставленные файлы — через час. `shell-backup` (у `ShellUpdater` один откат на предыдущую версию) остаётся, пока не совпадёт с работающей версией. Журналы: старше 14 дней, затем самые старые сверх 500 МБ, никогда 5 новейших и записанные за последний час. Меньше 5 ГБ свободно на системном диске — журналы 7 дней и копия поставленного пакета в `cache\updates`. Безопасность: `CleanupGuard` — только внутри `ProgramData\ClubShell`, папки установки и папки шелла (полный путь, не корень диска, сегмент `ClubShell`, сам не ссылка), после нормализации, ни одна папка до корня не junction/symlink, ссылки внутри удаляются как ссылки; кэш Windows Installer не наш. Одна строка в журнале агента; итог в heartbeat (`cleanup`, вне контракта) → «Состояние ПК»: «освобождено N МБ». Настройка «Автоочистка» (вкл. по умолчанию) на странице «Обновления ClubShell» — `clubs.auto_cleanup` (M0036), `PATCH /admin/updates {autoCleanup}`, в конфиг агента `storage.cleanup.enabled` (вне рекомендуемой формы, старые агенты игнорируют); выключено — агент не удаляет ничего (и старую чистку пакетов тоже). Сервер: в `Updates:StoragePath` по каналу последние `Updates:KeepReleases` (3) версий до текущей; никогда текущая, новее (публикатор грузит файлы до манифеста), версия любого ПК, папка, на которую указывает текущий манифест, папка моложе суток, не-версия и ссылка; `*.part` старше суток; раз в час в проходе обслуживания под его блокировкой (D-121: без транзакций, короткие запросы); строк обновлений в базе чистить нечего (одна строка `update_releases` на канал). `recover-agent.ps1` — те же правила в PowerShell (`-NoCleanup`; выключенная «Автоочистка» соблюдается), `prepare-image.ps1` — завершает раннер, удаляет задачу, папки чистит без перехода по ссылкам, `uninstall.ps1` — удаляет задачу. Старых имён служб/ключей Run в истории нет (служба всегда `ClubShellAgent`). Тесты: `UpdateCleanupTests` (поддельные ФС и список процессов, ссылка на реальном диске), `ReleaseCleanupTests`. На Windows не проверено. `server/contracts/openapi.*` не правится. |
| D-123 | Отчёт бездискового разработчика (п. 99, 1.0.33, гибриды на Windows 11): во время игры фокус каждые 1–2 с уходит к шеллу — Steam «сворачивается», Zero Hour выкидывает. В `shell.log` десятки пар `focus changed during the game` has_focus=false pid 8952 `steamwebhelper.exe` → `program brought to the front` → через 0,1–2 с has_focus=true **pid 0** → `the player came to the shell during the game` `input_ms` 0–16; то же для `generals.exe`/`GenToolUpdater.exe`; счётчик «came to the shell» высокий почти на всех гибридах. **Цикл по коду.** (1) `pid 0` — не окно без процесса: `WindowGuard::on_focus` при `has_focus=true` писал pid константой 0 (`let pid = if focused { 0 } …`); это событие `Focused(true)` **главного окна шелла**. (2) Шелл в игровом режиме сам себя не активирует (страж, проверка передачи и topmost-страж выключены), значит, окно шелла активировала Windows: когда активное окно игры/лаунчера скрывается или уничтожается (закрылось всплывающее окно Steam/CEF, `generals.exe` передал работу `GenToolUpdater.exe`, игра пересоздала окно), активируется следующее окно по Z — полноэкранное окно шелла сразу под игрой. (3) Обработчик фокуса в игре (SHELL_CHANGES 81) возвращал игру, только если `GetLastInputInfo` старше 1 с; любой ввод — движение мыши над игрой, клики в RTS, даже `Alt`, который `force_foreground` впрыскивает через `SendInput`, — давал `input_ms` 0–16 (шаг таймера 16 мс) и «игрок пришёл в шелл»: игра оставалась под шеллом (Steam выглядит свёрнутым, D3D-игра сворачивается сама). (4) Игрок возвращал программу из дока/«Перейти к игре» — `kiosk_focus_window`: при `bring_to_front` шелл теряет фокус (строка has_focus=false pid 8952 пишется раньше), затем строка `program brought to the front` — и всё повторялось. 1.0.34 (D-120) это не чинил: после 20 с «оседания» ввод снова считался выбором шелла; сторож возвращает только окно, закрывающее экран (окно Steam не закрывает), «ни у кого» (fg 0, переходное при передаче лаунчер → игра) считал шеллом и мог перехватить фокус у только что появившегося окна игры, а лимит 5 попыток сбрасывался при каждом возврате игры — пинг-понг раз в 2 с не ограничивался. **Решение — одна политика фокуса (`kiosk/focus_policy.rs`, чистые функции).** (а) «Игрок пришёл в шелл» — только явное действие: Alt+Tab переключателя на «Главный экран», «Назад» в HUD; клик по окну шелла (кнопка мыши нажата и курсор над окном процесса шелла — корень `WindowFromPoint`, т. к. дочернее окно WebView2 принадлежит процессу браузера — в момент активации); `Alt` зажат при выключенном переключателе киоска (системный Alt+Tab). Недавний ввод сам по себе не считается; в период оседания (D-120) — только явное действие. Передний план «ни у кого» (нет окна, окно уже уничтожено, pid 0), системный (панель задач, рабочий стол, Explorer) или чужой программы — никогда не «игрок пришёл в шелл». Клик/Alt+Tab запоминаются как выбор игрока (сторож тоже не трогает шелл). (б) Игра = pid агента + все потомки (D-120) + процессы из собственной папки игры (`own_folder`: `GenToolUpdater.exe` рядом с `generals.exe`) + известные помощники лаунчеров по имени образа (`steam.exe`, `steamwebhelper.exe`, `gameoverlayui.exe`, `GenToolUpdater.exe`, Battle.net, EA/Origin, Epic, Riot, Ubisoft, GOG Galaxy, Easy Anti-Cheat), даже запущенные раньше игры и не её потомки; смена переднего плана между ними — «всё ещё в игре». (в) Окно игры или помощника впереди никогда не перехватывается: ожидание окна после `running` не тянет игру поверх окна лаунчера, возврат при фокусе шелла и двойное переключение сторожа заново смотрят на передний план прямо перед действием. (г) Автоматический вывод игры вперёд (обработчик фокуса и сторож вместе) — не больше 6 раз за скользящую минуту, не раньше 5 с после выбора игрока; при исчерпании — одна строка предупреждения; передний план «ни у кого» сторож обрабатывает только со второго взгляда (500 мс). (д) Журнал: `focus changed during the game` — hwnd, pid, образ, класс, заголовок (60 символов) окна переднего плана и ввод (`button_down`, `cursor_on_shell`, `alt_down`) вместо константы pid 0; `foreground during the game` — каждая смена переднего плана во время игры (каждые 500 мс сторожа) с владельцем (`shell`, `shell panel`, `game`, `launcher helper`, `nobody`, `system`, `other program`); решения: `the player came to the shell during the game how=choice|click|alt+tab`, `the shell got the foreground during the game without the player; the game gets it back`, `… automatic switches paused for this minute`. Тесты Rust (`focus_policy`): последовательности из отчёта (Steam: steamwebhelper ↔ шелл без кнопки — возврат, ни разу «игрок пришёл»; Generals → pid 0 → GenToolUpdater → шелл — «в игре», ожидание, возврат), пинг-понг упирается в лимит и восстанавливается через минуту, pid 0/системные окна с кликом и Alt — не игрок, окна шелла (оверлей) и блокировка — не трогаются и не тратят лимит, Alt+Tab/HUD/клик/системный Alt+Tab — шелл остаётся, кнопка над игрой или курсор без кнопки — возврат, второй взгляд сторожа, папка игры и помощники. На реальном Windows не проверено: момент `Focused(true)` относительно отпускания кнопки (очень быстрый тап может не засчитаться кликом — тогда игра вернётся, игроку остаются Alt+Tab и HUD), `WindowFromPoint` над WebView2, поведение Steam/GenTool. Проверка в клубе: гибрид, вход → Steam → 10 мин без ввода: нет `came to the shell` без `how=choice|click|alt+tab`, окно Steam не уходит под шелл; Zero Hour через GenTool — то же; прислать строки `focus changed during the game`, `foreground during the game`, `game watch`. Контракты и `server/contracts/openapi.*` не правятся. |
| D-124 | Отключение питания во время или сразу после обновления агента (SHELL_CHANGES 98, 1.0.33): файлы нужной длины из одних нулей (NTFS успела записать длину, данные остались в кэше) — `C:\Program Files\ClubShell\Agent\appsettings.json`, `ProgramData\ClubShell\policies.json`, `crash-history.json`, `pending-update\shell.json`, `cache\media\index.json`, `themes\default/light/neon.json`. Хост агента падал до логгера (`InvalidDataException … appsettings.json — '0x00' is an invalid start of a value`, SCM 1053/7009/7000), ПК днями офлайн. **Запись.** Все записи файлов агента (Core, Agent, Windows) — через `ClubShell.Core.IO.AtomicFile`: временный файл рядом (`<имя>.<8 hex>.tmp`) → `FlushFileBuffers` (`FileStream.Flush(true)`) → `MoveFileExW(MOVEFILE_REPLACE_EXISTING \| MOVEFILE_WRITE_THROUGH)` (не Windows — `rename`); прямой перезаписи больше нет (состояние, кэши, маркеры, `shell.json`, `hosts`, `shell.token`, файлы аккаунтов игр, копии шелла при обновлении, пакеты при постановке/скачивании, задание и результат раннера). Шелл (Rust) — `atomic_file::write` (тот же порядок, `sync_all`), сейчас его единственный собственный файл — `pc-baseline.json`. **Чтение.** `StateFile`: пустой файл, только пробелы или любой байт `0x00` (в JSON и маркерах его не бывает), либо не разбирается → файл в `<имя>.corrupt-<UTC время>` (хранятся 3 последних), WARN, работа с пустым состоянием; ошибка ввода-вывода (файл занят) — не повреждение. Для DPAPI-файлов (токены, ключ клуба, пароль киоска, учётка шары) повреждение — только пусто/все нули. `agent.json`: последний загрузившийся — `agent.json.lastgood`; обнулённый (или не разбираемый при первой загрузке) → в `.corrupt-…` и восстановление из `.lastgood`, иначе из значений по умолчанию; синтаксическая ошибка при перезагрузке по наблюдателю (админ правит файл) — прежние настройки, файл не трогается. Файлы MSI не переносятся, а пропускаются: `agent.default.json` → встроенная в Core копия, `policies.example.json` → встроенная в агент копия (последний шанс без сервера и кэша), `shell.default.json` и темы — встроенные в агент/шелл. `appsettings.json`: встроенная копия — нижний слой конфигурации, у всех JSON-источников хоста `OnLoadException → Ignore` + WARN (`AppSettingsFallback`). При старте агента `ShippedFiles` (первый hosted service) переписывает из встроенных копий повреждённые/отсутствующие встроенные темы и повреждённые `appsettings.json`/`config\*.json` (повреждённые — в `.corrupt-…`; свои темы клуба и целые файлы не трогает); повреждённый `update-public.pem` — только ERROR (ключ не встраивается). Шелл: повреждённая тема из комплекта → встроенная копия той же темы (не `default`), попытка убрать файл и записать копию (обычно нет прав — пишет агент); `shell.json` не разбирается → встроенные значения (как и раньше). **Обновление.** Раннер (D-119) после успешного `msiexec`: `FlushFileBuffers` для всех файлов `Program Files\ClubShell\{Agent,Shell}` и `ProgramData\ClubShell\themes` (`AgentUpdateJob.InstalledDirectories`), чтение обратно (JSON разбирается, `.pem` не нули, `.exe/.dll` начинаются с `MZ`); повреждённые → один ремонт `msiexec /fvamus <msi> /qn … MSIRESTARTMANAGERCONTROL=Disable`, снова сброс и проверка; осталось повреждённым → ошибка в результате, служба всё равно запускается. Пока обновление не подтверждено (маркер отката агента или шелла моложе 30 мин — новая версия ещё не стартовала, — или задание раннера без результата), выключение/перезагрузка из шелла, кассы и расписания (`PowerCommands`) откладываются до 120 с с сообщением «ClubShell is finishing an update…» (`IUpdateInFlight`). Поставленный пакет агента теперь называется как файл релиза — D-125. `recover-agent.ps1` (шаг 2c): ищет нули/битый JSON в установленных файлах (ремонт через Windows Installer: с `-MsiPath` — копия под именем пакета, которое записал Windows Installer, иначе `/famus {ProductCode}`; `appsettings.json` — из встроенного в скрипт текста; тема — в `.corrupt-…`) и в файлах состояния `ProgramData\ClubShell` (в `.corrupt-…`, `agent.json` — из `.lastgood`). Тесты: `DamagedStateFileTests` (нули, обрезанный, пустой — для `StateFile`, `agent.json`, `agent.default.json`, `pending-update\shell.json`; раннер: ремонт и отказ; проверка установленных файлов), `DamagedShippedFilesTests` (`appsettings.json` нули/обрезан — хост собирается, встроенные значения; темы и `config` переписываются; `policies.json` и пример политики — встроенная политика), Rust `atomic_file`, темы. На Windows не проверено: `MoveFileExW`/`FlushFileBuffers` на NTFS при реальном отключении питания, служба с обнулёнными файлами, `ShippedFiles` под SYSTEM, `/fvamus` раннера, шаг 2c скрипта. `server/contracts/openapi.*` не правится. |
| D-125 | `ClubShellSetup-1.0.33.exe /repair /quiet` → `0x80091007` (SHELL_CHANGES 100): `Hash mismatch for path …\Package Cache\.unverified\WebView2Runtime, expected 88F03872…`. Пакет WebView2 в bundle был удалённым: загрузчик Evergreen скачивался по плавающей ссылке Microsoft (`fwlink …2124703`) и сверялся с SHA-512, зашитым при сборке; Microsoft перевыложил файл — падали установка на новый ПК и любой ремонт (из-за `RepairArguments` уже установленный Runtime считался «ремонтируемым», и `/repair` скачивал его снова). Ремонт самим MSI из релиза шёл только после переименования в `agent-1.0.33.msi`: под этим именем агент ставил обновление, и Windows Installer запомнил его как источник (иначе 1603 SECREPAIR). **Решение.** (1) Загрузчик **встроен** в bundle (`ExePackage SourceFile=$(var.WebView2Bootstrapper) Compressed="yes"`, без `DownloadUrl`/хеша в исходниках: WiX хеширует встроенную копию при сборке, bundle ничего не скачивает). `package.ps1` берёт его из `installer\assets\MicrosoftEdgeWebView2Setup.exe`, при отсутствии скачивает и принимает только с действительной подписью Authenticode «O=Microsoft Corporation»; в CI (`ci.yml` «Agent installer», `release.yml`) файл в `actions/cache` (ключ `webview2-bootstrapper-v1`), в репозиторий не коммитится. (2) Нет `RepairArguments` — ремонт bundle не трогает WebView2. (3) `DetectCondition` — версия `pv` во всех местах из документации Microsoft: `HKLM\SOFTWARE\WOW6432Node\…\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}`, `HKLM\SOFTWARE\Microsoft\…` (64-битное представление) и `HKCU\Software\Microsoft\…`; установлен — не пусто и не `0.0.0.0`. ПК с WebView2 без интернета ставится, ПК без WebView2 — загрузчик ставит Runtime из интернета. (4) MSI кэшируется под именем файла релиза (`MsiPackage Name="ClubShell-$(var.ReleaseVersion).msi"`, `ReleaseVersion` из `package.ps1`), агент ставит обновление под тем же именем (`UpdateApplier.StagedFileName`: `ClubShell-<версия>.msi`, `ClubShellSetup-<версия>.exe`; очистка D-122 узнаёт оба имени) — `msiexec /fvamus ClubShell-<версия>.msi` из релиза работает без переименования (для ПК, уже обновлённых под `agent-*.msi`, `recover-agent.ps1` копирует MSI под записанное имя). Тест `InstallerBundleTests` разбирает `Bundle.wxs`/wixproj/`package.ps1`/workflow: нет `DownloadUrl`/`RemotePayload`, нет `RepairArguments`, три поиска `pv` в `DetectCondition`, имя MSI. WiX/Windows в этой сессии не запускались: сборку bundle проверяет CI-задача «Agent installer (WiX MSI + bundle)»; `/repair /quiet` на ПК с 1.0.33 (ожидается 0 или 3010), чистый ПК без WebView2 и ПК без интернета с WebView2 — проверить в клубе. `server/contracts/openapi.*` не правится. |
| D-126 | «Не удалось установить соединение с Battle.net» в DotA (Warcraft III 1.26a через iCCup), просьба владельца «Сделай всё необходимое, чтобы в Доте не было таких ошибок из-за шелла… найди до единого». Классический Battle.net 1.26a не обслуживает: онлайн только через iCCup Launcher, который настраивает `war3.exe` на шлюзы iCCup. Ошибка значит одно: `war3.exe` пошёл на штатный список `*.battle.net` (`HKCU\Software\Blizzard Entertainment\Warcraft III`, `Battle.net Gateways`, REG_MULTI_SZ) или не дотянулся до шлюза iCCup. **Аудит каждой подсистемы ClubShell (по коду; на ПК не проверено).** Может стать причиной: (1) карточка запускает `war3.exe`/`Frozen Throne.exe`, а не лаунчер — iCCup не участвует; (2) лаунчер с «без прав администратора» (`RunAsInvoker`, SHELL_CHANGES 96): лаунчер с манифестом `requireAdministrator` идёт без прав и может не настроить `war3.exe`; (3) лаунчер без обоих флагов — ошибка 740 (`stage: elevation`), не запуск вовсе; (4) «с правами администратора» на ПК, где игрок не администратор: лаунчер работает как LocalSystem и пишет шлюзы в `HKU\S-1-5-18`; если он запускает `war3.exe` с понижением прав (под игроком), тот читает HKCU игрока — а профиль игрока сбрасывается после каждой сессии (`ProfileResetService`), шлюзов там нет; (5) веб-фильтр: `iccup.com` не был защищённым доменом — в `blockedDomains` (или по `*.`) он уходил в hosts `0.0.0.0`; правила по адресам (`blockResolvedIps`) блокировали **все** порты адреса — шлюз iCCup на общем адресе с заблокированным сайтом пропадал; (6) брандмауэр: при первом прослушивании (хост игры на 6112) Windows спрашивает «Разрешить доступ?» — игрок без пароля администратора не ответит, окно всплывает поверх полноэкранной игры, хост закрыт. Не причина (с доводами): журнал/среда/рабочая папка (`ProcessLauncher`: папка exe, среда игрока, `__COMPAT_LAYER` только с `runAsInvoker`); job-объект (`GameJobLimits`: только `AllowBreakaway`, без UI-ограничений, не kill-on-close); `registryValues`/`registryDefaults` (пишут только то, что задал клуб; для админ-игры — и в `HKU\S-1-5-18`); синхронизация настроек D-114 (только файлы из `settingsPaths`, у Warcraft III пресета нет; теперь и `…\iccup…` никогда не переносится — вход iCCup не уедет к другому игроку); пул аккаунтов (`requiresAccount: false`, инжектор Battle.net касается только игр лаунчера battleNet); политики Explorer (`PolicyRegistry`: TaskMgr/Run/ControlPanel/WinKeys, нет DisallowRun/SRP/AppLocker), USB, питание; allow-list процессов (игра, её job и дети игры защищены, `war3.exe` по имени — D-117; iCCup-античит — ребёнок лаунчера или `war3`); анти-чит монитор (для `antiCheat: none` в ходе игры не проверяет; `policy.anticheat.required` отказал бы в запуске своей ошибкой, не Battle.net); очистка D-122 (только образы ClubShell по пути); клавиатурный хук (в игре блокирует только Win-сочетания и Ctrl+Shift+Esc, Alt+Tab — свой переключатель, Alt+буквы WC3 проходят; стрелки — только пока открыт переключатель); фокус/D-120/D-123 (не трогает сеть; поправлено: окно лаунчера iCCup поверх игры больше не выбирается вместо полноэкранного `war3`); hosts вне блока ClubShell сохраняется, `battle.net`/`blizzard.com` уже защищены; `dnsServers` политики — если клуб поставил фильтрующий DNS, который режет iCCup, это видно только на ПК (ClubShell сам DNS не фильтрует); лимиты времени/предупреждения/HUD (окна шелла не трогают сеть); офлайн-режим (каталог из кэша, запуск тот же). **Решение.** Агент: `iccup.com` в `DnsFilter.ProtectedDomains` (никогда не в hosts, его адреса не в блок-правилах); правила веб-фильтра по адресам — только TCP 80/443 (`WebFilterPolicyModule.BlockedPorts`): игровые порты на общем адресе (6112–6119) не трогаются; `GameFirewall` — входящее «разрешить» для exe игры и её `gameProcessNames` в той же папке (`ClubShell-Game-<id>-<n>`, перед запуском, раз за запуск агента; не для exe в `C:\Users`/temp); `Warcraft3Support` — перед запуском план (как и под кем запускается) и шлюзы HKCU игрока и LocalSystem, предупреждение о заведомо неработающей карточке, после запуска — личность процесса (`ProcessIdentity`: SID, elevated), у каждого процесса job и преемника тоже; для админ-игры, запущенной как LocalSystem, список шлюзов LocalSystem копируется в HKCU игрока до запуска и 3 минуты после (только читаемый список и только когда отличается — пустой у системы никогда не стирает игроку); при выходе — шлюзы обоих HKCU. `ElevatedGameGuard`: оболочку, браузер, Explorer, `rundll32`/`OpenWith`, редакторы, которые игра с правами администратора запускает **с правами** (ссылка «Регистрация» в окне лаунчера), агент закрывает — иначе это браузер от SYSTEM на столе игрока. Шелл: всё, что называется `*iccup*`, — помощник лаунчера (D-123), окно семьи, закрывающее экран, выигрывает у самого переднего. Сервер: сид «DotA (iCCup)» — `runAsAdmin: true` (лаунчер требует прав; без них — 740 или не настроенный `war3`), `gameProcessNames: ["war3.exe"]`, пояснение в описании; сидовые строки клубов обновляются сами при старте сервера, карточки, которые владелец менял (`origin = 'club'`), не трогаются — `AdminGame.advice` (`GameAdvice.For`: `iccupBypassed`, `iccupNotElevated`, `iccupNoGameProcess`), в консоли строка в списке и предупреждения в карточке с кнопкой «Применить рекомендованные настройки» (меняет форму, сохраняет владелец). Выбор `runAsAdmin` против `runAsInvoker`: под игроком лаунчер и `war3` в одном HKCU, но лаунчер, требующий прав, может не сработать — это и есть ошибка; с правами на ПК без админа — LocalSystem (риски: HKCU системы — закрыто зеркалом шлюзов; программы от SYSTEM — закрыто `ElevatedGameGuard`; хук клавиатуры шелла не видит клавиш в окне с правами, UIPI). Предзаписывать шлюзы iCCup в каталог не стали: адрес шлюза iCCup отсюда не проверить, а `registryValues` пишутся поверх перед каждым запуском и могли бы перебить настройку лаунчера. Тесты: агент `Warcraft3Tests` (распознавание, предупреждения, разбор шлюзов, зеркало, правила брандмауэра, защищённый домен и порты, guard, iCCup в настройках), шелл `focus_policy`/`front`, сервер `GameAdvice` (теория + API) и сид, e2e консоли (мок: предупреждения и кнопка; реальный сервер: сохранение и отметка в списке). Не проверено без ПК/iCCup: что iCCup Launcher действительно пишет `Battle.net Gateways` (а не правит память `war3`), запускает ли он `war3` с понижением прав, имена его процессов/античита, адреса шлюзов; поведение под LocalSystem. Первый же запуск по журналу агента (`Warcraft III … gateways`, `runs as`) это покажет. `server/contracts/openapi.*` не правится. |
| D-127 | Пункт 101 запроса бездиска и просьбы владельца: «Панель NVIDIA» из киоска (мониторы 240–400 Гц дают в режимах 4:3 только 60 Гц; CS2 «4:3 растянутое» спасает «Регулировка размера и положения рабочего стола» → «Во весь экран», масштабирование на ГП, «Замещение режима масштабирования, заданного играми»), затем «нужно, чтобы игроки могли запускать» и «сделай откат после перезагрузки». **Что было.** В шелле уже была кнопка панели видеокарты для игрока («Этот ПК», `pc_gpu_panel_open`: Store-приложение через `IApplicationActivationManager` от имени игрока, классическое — дочерним процессом; на время окна охрана киоска снята, `Kiosk::begin_external_window`, при выходе игрока окно закрывается), но `features.gpuPanel` по умолчанию выключен, без ПИН-пути для администратора, и агент о панели не знал: в режиме allow-list процессов `nvcplui.exe` мог быть убит. **Решение.** IPC `sys.gpuPanels` / `sys.openGpuPanel` (токен `sys.unlockAdmin` — администратор, без токена — игрок в открытом сеансе при `features.gpuPanel`; неверный токен — `unauthorized`, без сеанса — `forbidden noSession`, выключено — `policyDenied`): агент проверяет вызывающего (не только кнопку), видеокарту по инвентарю (NVIDIA/AMD/Intel по имени модели) и установку для учётки киоска (Store-пакет в `AppxAllUserStore\<SID>`, иначе папка пакета в WindowsApps; классика — Program Files / `HKLM\SOFTWARE\AMD\CN InstallDir`; `notFound notInstalled` → «Панель NVIDIA не установлена»), и на время работы панели исключает из allow-list только её процессы (по имени образа и папке установки, только в сеансе киоска; `IProtectedProcesses`). Разрешение снимается, когда процессов панели не осталось, если она не появилась за 60 с, или когда сеанс, в котором её открыли, закончился (или начался после открытия администратором) — тогда агент закрывает панель, следующий игрок её не получит. Запускает панель сам шелл (уже в сеансе киоска от игрока, без повышения прав, тем же путём, что раньше), а не агент через `explorer.exe shell:AppsFolder\…`: `explorer.exe` в сеансе без рабочего стола может стать оболочкой Windows (рабочий стол и панель задач у игрока — то, что закрывает D-119). Фокус: панель — «одобренное внешнее окно», как программа, открытая игроком: охрана и подмена фокуса стоят, пока окно открыто (D-120/D-123 не меняются: во время игры чужая программа — `Elsewhere`, не возвращается), переключатель Alt+Tab (D-113) её показывает. Панель администратора (ПИН): «Панель NVIDIA» / «Настройки AMD» / «Настройки Intel» — только для карты ПК и установленной панели, и «Сохранить настройки видеокарты как стандарт ПК» (`sys.saveGpuBaseline`). Старый агент (без `sys.openGpuPanel`) — прежнее поведение шелла. Журнал: кто открыл (администратор / логин игрока), что разрешено, процесс найден, конец разрешения и почему. **Откат.** Настройки панели NVIDIA — драйверные и общие для ПК: сброс профиля игрока их не возвращает, следующий игрок получил бы чужие. Агент хранит стандарт ПК в `ProgramData\ClubShell\gpu-baseline\` (атомарная запись, D-124): база профилей драйвера (DRS, «Управление параметрами 3D», через `nvapi64.dll`: `nvapi_QueryInterface` с идентификаторами из `nvapi_interface.h` — `NvAPI_Initialize`, `DRS_CreateSession`, `DRS_LoadSettings`, `DRS_SaveSettingsToFile`, `DRS_LoadSettingsFromFile`, `DRS_SaveSettings`, `DRS_DestroySession`; сравнение по SHA-256 выгрузки) и значения масштабирования экрана из реестра (`Scaling` путей `GraphicsDrivers\Configuration` — «Во весь экран»/«Сохранять пропорции» — и значения с «Scaling» в имени у `nvlddmkm\State\DisplayDatabase`, где драйвер держит «масштабирование на ГП» и «замещение режима»). Стандарт сохраняет администратор кнопкой; без стандарта агент при первом старте сам берёт текущее состояние (свежий клуб тоже откатывает изменения игроков). При первом старте агента после каждой загрузки (отметка загрузки в `last-boot.json`: перезапуск агента днём не откатывает игрока) и не во время сеанса (ждёт его конца) восстанавливает отличия и пишет в журнал, что именно. Бездиск, где C: каждый раз из образа: стандарт и база драйвера приходят из образа вместе, отличий нет — ничего не делается; стандарт снимают на эталоне. AMD и Intel: документированного безопасного способа прочитать и вернуть их настройки нет (ADLX — нативный C++ SDK), откат не делается; игрокам эти панели видны только со вторым переключателем владельца «Игроки могут открывать панели AMD и Intel» (`limits.gpuPanelOtherVendors`, вне контракта, по умолчанию выключен → `games.gpuPanel.otherVendorsForPlayers` агента); администратору — всегда. **Сервер.** `features.gpuPanel` по умолчанию включён (M0037 один раз включает сохранённый `false`, версии растут, ПК получают конфиг); новый ключ `limits.gpuPanelOtherVendors` проверяется как bool, его изменение поднимает `config_version`; мок-сервер так же. Консоль: «Игроки могут открывать панель видеокарты» (фичи) и раздел «Видеокарта на ПК». `server/contracts/openapi.*` не правится. Тесты: агент (`GpuPanelServiceTests`: доступ, вендор/установка, разрешение и его конец, закрытие при смене сеанса; `GpuBaselineTests`: снятие, сравнение, восстановление только отличий, один раз за загрузку, ожидание конца сеанса, нет DRS), контракты, Rust (`for_players`, старый агент, окно панели в Alt+Tab), e2e шелла (`?gpu=nvidia|amd|none`, `?gpuPlayers=all`), сервер (конфиг, миграция), e2e консоли на моке и реальном сервере. **Не проверено без ПК с NVIDIA:** идентификаторы и поведение NvAPI DRS из службы в сеансе 0, побайтовая стабильность выгрузки DRS (иначе откат просто повторяется на каждой загрузке), какие именно значения реестра пишет «Регулировка размера и положения» и применяются ли записанные при старте службы значения к ближайшему входу (если нет — к следующей перезагрузке), имя процесса UWP-панели (`nvcplui.exe`), путь AMD Software. |
| D-128 | Регрессия 1.0.34-beta.2 на тестовом ПК: «не могу свернуть лаунчеры (окно) Steam — при сворачивании снова выскакивает». **Причина.** Свернули Steam → Windows активирует следующее окно — шелл; обработчик фокуса (D-123, `kiosk/mod.rs` `on_game_focus` → `FocusPolicy::shell_focused`) не видит явного действия (клик был по заголовку Steam, не по шеллу) → `Action::Reclaim` → `GameFront::reclaim` брал первое окно игры из `program_windows()` (свёрнутые туда входят) и `bring_to_front` делал `SW_RESTORE`. То же делало ожидание окна после `running` (`wait_game`). **Решение (`focus_policy.rs`, `front.rs`).** (а) Свёрнутое окно никогда не восстанавливается автоматически (`FocusPolicy::may_raise` перед каждым выводом вперёд: reclaim, ожидание окна, сторож — `judge` и раньше брал только несвёрнутые). Исключение D-120: в период оседания — окно игры с `WS_EX_TOPMOST` (Direct3D держит окно эксклюзивного полноэкранного режима в топмост-слое, стиль остаётся и у свёрнутого; окно Steam/лаунчера топмост не бывает), которое игрок не сворачивал: его свернула смена режима экрана при запуске. (б) Сворачивание — уход игрока: если окно игры/помощника, бывшее последним впереди (`GameFront::last_game_side`, сторож обновляет каждые 0,5 с), теперь `IsIconic` — при фокусе шелла (`Came::Minimize`) или на следующем взгляде сторожа (передний план может остаться на свёрнутом окне) — это выбор игрока как Alt+Tab в шелл, а окно не выводится вперёд, пока игрок сам не вернёт его (док, панель задач, Alt+Tab). Не в период оседания для топмост-окна (исключение D-120). (в) Клиенты лаунчеров (`LAUNCHER_HELPERS`: Steam, steamwebhelper, Battle.net, Epic, EA, Riot, iCCup…) не выводятся вперёд автоматически никогда, кроме случая, когда агент сообщил сам лаунчер (плитка «Steam»: его окна и есть игра; D-123 с CEF-всплывающим окном работает, но не для свёрнутых). Каждое решение — строка журнала (окно, iconic, topmost, reason). Защита D-123 от пинг-понга и восстановление D-120 сохранены. Ограничение: игрок, свернувший игру в эксклюзивном полноэкранном режиме в первые 20 с после запуска (кроме Alt+Tab/«Назад», которые считаются выбором), получит её обратно — так же выглядит сворачивание сменой режима. |
| D-129 | Отмена пополнения (D-91) снимает и бонусы автоматизации: раньше правило `topupAtLeast` оставалось в силе, и кассир мог «пополнить — отменить» по кругу, оставляя клиенту бонус каждый раз. Бонус правила ссылается на своё пополнение (`ref`, `meta {kind: topUpRule, ruleId, reached}`), `reached` — порог правила на тот момент. Уже потрачен — `409 topUpSpent {account: bonus}`, как бонус ступени. Исправление суммы даёт то же, что одно правильное пополнение: бонусы порогов, до которых правильная сумма не дотягивает, снимаются; остальные переносятся на правильное пополнение (снять и начислить в одной операции, второй раз не платятся), новые пороги срабатывают после commit. Гонка: правило сначала блокирует кошелёк, как отмена, и по отменённому пополнению не срабатывает. Бонус правила за собственное пополнение владельца (D-101) — тоже операция владельца, вне смены. Ссылки нет у бонусов правил, начисленных до этой версии: их отмена не снимает |
| D-130 | Автопродление (`limits.autoExtendMinutes`) не продлевает сеанс по пакету: оно покупало ещё один целый пакет по полной цене вместо заданных минут, и вернуть его нельзя. Такой сеанс заканчивается как без автопродления (`ending`, затем `timeUp`); почасового тарифа взамен сервер не выбирает |
| D-131 | Бесплатная покупка времени (нулевая цена, скидка 100 %) строки леджера не пишет, поэтому её минуты записываются событием `session_events (source=server, type=freeTime, data {minutes, package, opening})`, и возврат (§5.7) перебирает его вместе со списаниями: раньше неиспользованные бесплатные минуты возвращались как оплаченные. У сеансов, открытых до этой версии, бесплатное время — разница между купленным и записанным: начало сеанса, если списания за начало нет, иначе — последнее продление |
| D-132 | Тик сеансов: одна транзакция на сеанс вместо одной на пачку до 100. Раньше при более чем 100 открытых сеансах с постоплатой одни и те же могли не попадать в пачку и играть сверх лимита; ошибка одного сеанса откатывала всю пачку; вторая и следующие блокировки кошельков шли после блокировки смены — дедлок с выдачей и отменой пополнения. `lock_timeout` — 2 с, после первого ожидания впустую в проходе — 100 мс, чтобы занятая смена не складывалась по всем сеансам. Массовая перезагрузка с `includeBusy` остаётся одной транзакцией, но блокирует все сеансы и кошельки до первого расчёта (§4.4) |
| D-133 | Happy hour через полночь (22:00–06:00) принадлежит дню, когда окно открылось: «пятница» — ночь с пятницы на субботу. Раньше скидка действовала в пятницу с 00:00 до 06:00 и пропадала в субботу после полуночи. Одно правило с акцией пополнения (`ClubTime.WindowDay`), мок — так же |
| D-134 | M0038: индексы `sessions (club_id, ended_at) WHERE state = 'ended'` и `sessions (club_id, started_at)` — карта зала (`GET /admin/overview`, раз в 2 с с каждой кассы) и отчёты читали историю сеансов целиком. `CREATE INDEX CONCURRENTLY`, как M0035: запись сеансов на время построения не блокируется |
| D-135 | Воркер, упавший с исключением, останавливал весь сервер: `GitHubImport` не ловил ошибки БД, .NET гасит хост с кодом 0, а Railway с `ON_FAILURE` такой процесс не поднимает. **Решение.** (а) Ошибка прохода `GitHubImport` — строка журнала, следующий проход по расписанию; любая ошибка проверки, кроме отмены, — `state=failed` (внутренние — без подробностей, они в журнале). (б) `Program.cs` ставит код выхода 1, если какой-либо `BackgroundService` завершился ошибкой (`WorkerFaults`). (в) `railway.toml`: `restartPolicyType = "ALWAYS"` — покрывает и остановку при потере `CSHub` (D-121). |
| D-136 | Сид игр и товаров при нескольких клубах: `games.id`/`products.id` уникальны на весь сервер, поэтому строки получал один клуб, а новый оставался с пустыми каталогом и баром. **Решение.** `SeedIds`: `id` файла остаётся у клуба, которому уже принадлежит (в новой базе — у первого по `created_at`), остальные получают постоянный `id` из клуба и `id` файла. Существующие строки не меняются; клуб без строк получает их при следующем старте. Там же: старт поднимает `config_version` всех клубов, а не только первого (в конфиге ПК значения `appsettings`). |
| D-137 | Правило с `minutesLeft`/`pcIdleMinutes` = 10¹⁸ сохранялось и роняло проход воркера для всех клубов сервера. **Решение.** `PATCH /admin/club`: больше 1440 минут (предел консоли) — 400 `max`; уже сохранённое большее значение воркер ограничивает десятью годами. Ошибка одного клуба в `ClubTickWorker`, `HealthWorker` и `IdleAsync` — строка журнала, остальные клубы обрабатываются (`PerClub.ForEachAsync`). |
| D-138 | Вебхуки и ролики шли одной очередью на весь сервер: получатель, который не отвечает, или ссылка с таймаутом 300 с держали все клубы. **Решение (`PerClub.DrainAsync`).** Выборка по очереди из каждого клуба, клубы параллельно (вебхуки — 8, ролики — 4), внутри клуба по порядку; через 10 с клуб отдаёт остаток строк следующему проходу. Ошибка строки не трогает другие; ссылка ролика, которая не является адресом, — `notAVideo`, непредвиденная ошибка — повтор с задержкой. |
| D-139 | Тело запроса до проверки отправителя: Kestrel принимал 30 МБ на любом маршруте, а загрузка настроек игрока читала zip до проверки ссылки. **Решение.** Общий предел 4 МБ (`BodyLimit`; больше — 413 или, если тело читает проверка подписи, 400 `body`/`parse`), файлы поднимают его сами после проверки: пакет обновления — 2 ГБ, ролик — `Trailers:MaxBytes`, картинка — 5 МБ (сверх — понятная ошибка), настройки игрока — `PlayerSettings:MaxBundleBytes`. Неизвестная ссылка загрузки — 404 до чтения тела. Ограничителя анонимных запросов по IP нет: клуб из 60 ПК выходит с одного адреса. |
| D-140 | ПК, переставший читать сокет, навсегда занимал очередь отправки: закрытие (замена соединения, отзыв, остановка сервера) ждало её без срока, новый сокет этого ПК не начинал работу. **Решение.** Срок закрытия (5 с) идёт с начала закрытия, а кадр, не ушедший за `Realtime:SendTimeoutSec`, обрывает соединение (`sendTimeout`). |
| D-141 | Офлайн-событие `extended` несёт `idempotencyKey` и `tariffId` (вне контракта, старый агент их не шлёт). С ключом сервер узнаёт уже списанную онлайн-покупку по ключу (`meta.idempotencyKey` списания, у бесплатной — в записи `freeTime`), а не по окну ±2 минуты: вторая настоящая покупка тех же минут больше не пропадает, а поздний повтор первой не списывается дважды — и наоборот: онлайн-запрос с ключом уже учтённого офлайн-события возвращает сеанс без списания. `tariffId` — по какому тарифу считать и на какой переходит сеанс. Без ключа — прежнее окно (`SessionService.ApplyAsync`). |

### 12.2 Изменения контракта (PR в club-contracts, ведёт лид, владелец не нужен)

1. `getBalance` и `getTransactions` → required (агент на 501 отдаёт шеллу жёсткую ошибку). `reportAntiCheat` → required
   (204).
2. Добавить `/users/{userId}/game-settings*`: list, DELETE — required; GET, PUT и upload-target — notImplemented.
3. Добавить `PATCH /admin/games/{id}` (required) и поле `AdminGame.settingsPaths`. Добавить `GET /admin/network` и
   `POST /admin/network/clubs` как notImplemented.
4. `429 rateLimited` для `POST /admin/login` (`details.retryAfterSec`, `details.scope`: `source` | `club` | `trusted`,
   D-76). В описании `staffBearer` указать, что `ck_` принимается как токен владельца.
5. Добавить правила `tariffZone`/`tariffTime` в 403 для `adminOpenSession` и `adminExtend`; `transaction` в ответе
   topup уже есть.
6. Операция подтверждения QR, например `POST /admin/qr/{token}/confirm` (касса) — либо флаг `features.qrLogin`.
7. Пометить в описании: сброс пароля кассиром отзывает токены пользователя.
8. `HeartbeatResponse.pendingCommands` и AsyncAPI §7: не считать команды, доставленные по текущему живому WS за
   последние 5 мин (правило N1, §6.4). Сейчас контракт их включает («включая уже отправленные по WS») и обещает
   совпадение с `GET /agents/{pcId}/commands`; сервер отдаёт меньше.
9. `createSession`: `minutes` обязателен только для почасовой **предоплаты** (киоск для постоплаты его не шлёт, а
   абзац об офлайне сам говорит, что агент подставляет `maxOfflineMinutes`). Сервер уже так и принимает (§5.2 п. 8).
10. `SessionExtendedData`: необязательный `idempotencyKey` онлайн-продления, ответ на которое агент потерял — сервер
    сверял бы по нему, а не по времени (§5.12).
11. AsyncAPI `pushUserRevoked`: уточнить, что `logout` самого ПК его не вызывает.
12. `adminExtend`: добавить `403 Forbidden`. Сервер отвечает `403 policyDenied` (`pcMaintenance`, `blacklisted`,
    `minorCurfew`, `tariffZone`, `tariffTime`, §5.6), а контракт объявляет только 200/400/401/402/404/409/500.
13. `adminLogin`: необязательное поле `clubCode` в `AdminLoginRequest` (сервер с несколькими клубами, «Платформа» в §11); `400
    validation field=clubCode reason=required`, когда кодов несколько, а код не прислан. Необязательное поле `deviceId`
    (22–86 символов base64url; другое значение сервер пропускает, не отвечая 400) — браузер, которому клуб доверяет (D-76).
14. Касса (§11, «Касса: смена и выбор клиента»): `409 conflict reason=shiftClosed` у `adminTopUp` (409 не объявлен вовсе),
    `adminOpenSession`, `adminExtend`; поле `payment` в `AdminOpenSessionRequest` и `adminExtend`; поле
    `AdminShiftTotals.topUpByMethod`; операция `GET /admin/clients/lookup`.
15. Касса, часть 2 (§11, «Касса, часть 2»):
    - `prepaid` в `AdminOpenSessionRequest`;
    - операции `POST /admin/sessions/guest`, `POST /admin/wallet/payout`, `POST /admin/shift/cash`,
      `GET /admin/shift/operations` (`Idempotency-Key` обязателен у трёх POST);
    - `settleDebt` в `AdminTopUpRequest` и `409 noDebt | debtChanged {debt}`;
    - лишние поля ответов: `AdminSessionResult.user | payment | payable` и `balance` у завершения; `AdminPriceQuote.rule |
      minutes`; `AdminSeat.signedIn`; `AdminOverview.guestDebts[].role`, `guestRefunds[]`; `AdminShiftTotals.cashIn |
      cashOut | payouts | apiCash`; `AdminShift.expectedCash | closedBy`; `AdminShiftState.expectedCash`;
    - `AdminAuditAction` + `cashIn`, `cashOut`, `payout` (`x-enum-added`);
    - `AdminLimits` + `guestPostpaid`, `guestDebtLimit`, `memberDebtLimit`, `cashOutOwnerOnly`;
    - `403 forbidden reason=pcOccupied` у `login` и `guestLogin`;
    - `403 policyDenied` `postpaidNotAllowed | tariffZone | tariffTime` у `adminOpenSession`; `409 priceChanged {total}` у
      `adminExtend`;
    - AsyncAPI `pushUserRevoked`: причины `sessionEnded` и `seatTaken`.
16. Касса, часть 3 (§11, «Касса, часть 3»):
    - `callAdmin` → required (реализован: `201 {ticketId, createdAt, queuePosition}`; `admin_calls UNIQUE(pc_id, at)`
      сводит вызов и его копию из телеметрии); `features.callAdmin` — выбор владельца, по умолчанию `true`;
    - операции `POST /admin/shop/sales`, `POST /admin/shop/sales/{id}/void`, `POST /admin/sessions/move`,
      `POST /admin/pcs/commands` (`Idempotency-Key` обязателен, строгая проверка тела), `POST /admin/products`,
      `DELETE /admin/products/{id}`, `POST /admin/calls/{id}/ack`, `POST /admin/calls/{id}/resolve`;
    - поле `expectedStockQty` в `adminUpdateProduct` и `409 conflict stockChanged {stockQty}`; поле `sessionIds` в
      `POST /admin/pcs/commands` (с `includeBusy`; причина `400 sessionIds includeBusy`); `notified: null` в ответе
      `POST /admin/calls/{id}/ack` (вызов уже был принят или закрыт);
    - причины: `409 saleExists {sale}`, `outOfStock {productId, available}`, `notSellable {productId}`, `priceChanged
      {total, prices}` у продажи; `alreadyVoided`, `saleShiftClosed`, `403 forbidden voidWindow {minutes}` у аннулирования;
      `pcBusy {pcId}`, `targetOffline`, `targetHasLocalSession`, `sessionEnding`, `sessionMoved`, `tariffZone {zone}` у
      пересадки; `409 sessionMoved` у `adminEnd`; `409 idempotencyKeyReused` у четырёх строгих маршрутов;
    - лишние поля ответов: `AdminOverview.calls[] (AdminCall)`; `AdminShiftTotals.shopByMethod | shopVoids |
      shopVoidCount`; `AdminToday.shopByMethod`; `AdminOperation.saleId | method | lines | voided | voidOfAt | fromPc`;
      `Reports.topProducts` из продаж бара;
    - `AdminAuditAction` + `shopSale`, `shopVoid`, `sessionMove`, `callAck`, `callResolve`, `stockCreate`, `stockArchive`
      (`x-enum-added`; до этого `adminControl` их не показывает, D-68);
    - AsyncAPI `pushUserRevoked`: причина `seatMoved`; `pushSessionUpdated` старому ПК с «видом завершения» пересаженного
      сеанса; `endSession` (`/sessions/{id}/end`) — `409 sessionNotActive` для ПК, с которого сеанс пересадили, и
      `postSessionEvents` — `204` (события только записываются) для него же.
17. Касса F «Командный центр» (D-71): лишнее поле ответа `AdminSeat.game {id, title, coverUrl, heroUrl} | null`
    (`AdminSeat` в вендоренном контракте без `additionalProperties: false`, поэтому `openapi.yaml` не меняется).
18. Игровой диск (D-73): лишнее поле ответа `gamesVolume` (`HeartbeatGamesVolume | null`) в `AdminHallPc` и
    `AdminPcHealth` (обе схемы без `additionalProperties: false`, `openapi.yaml` не меняется); `GET /games` без
    Vanguard-игр (D-74) — поведение, схема ответа та же.
19. Доказательство перерегистрации (D-78), только текст описаний, схемы и REF не меняются: `register` может нести уже
    определённые `X-Timestamp`/`X-Signature` (подпись текущим секретом ПК); с верным доказательством ответ несёт прежний
    `signingSecret`; `403 pendingApproval` получает и одобренный ПК, чья перерегистрация не доказана; фраза описания
    `register` о повторной регистрации «каждое утро» верна только для агентов до 1.0.18.
20. Сверка SHELL_CHANGES 2026-10-25 (п. 24, 25), пока вне контракта: `HeartbeatRequest.kioskUser`
    (`HeartbeatKioskUser {name, ready, problem?, privilegedGroups?, autoLogon?, forceAutoLogon?, autoLogonCount?}` —
    последние три по п. 76, `problem` — `privilegedAccount` | `missing` |
    `provisioningFailed`) — сервер сохраняет его в `last_heartbeat` вместе с остальным телом; `AdminHallPc.stateless` и
    `AdminPcUpdateRequest.stateless` (D-79). Схемы этих объектов открыты, проверки ответов и дрейф по REF не задеты.
21. Своя политика клуба (D-80), пока вне контракта: `GET /admin/policy` → `{policy: Policy, custom: boolean}`,
    `PUT /admin/policy` (тело `Policy`) и `DELETE /admin/policy` с тем же ответом, только владелец. IPC
    `sys.adminExit` (`SysAdminExitRequest {adminToken, minutes?}` → `SysAdminExitResponse {resumeAt}`) — протокол
    шелл↔агент, в club-contracts его нет.
22. Сверка SHELL_CHANGES 2026-11-05 (п. 57, 60, 62), пока вне контракта: `HeartbeatAntiCheat.faceitInstalled`
    (`boolean | null`, драйвер FACEIT Anti-Cheat установлен и подписан; п. 43) — схема открыта, сервер сохраняет его в
    `last_heartbeat`; правка для club-contracts — в ответах на п. 48–85. Описание закрытия сокета агентом
    (`reboot` | `shutdown`, иначе причины нет) — в `pcs.goodbye_reason` (M0016): ПК, ушедший на плановую перезагрузку и
    не вернувшийся за `Agents:PlannedOfflineMin`, даёт `pcOffline` с `afterPlannedReboot: true` в данных события и
    вебхука; ПК без постоянного диска, сказавший goodbye и без сокета, перерегистрируется без доказательства сразу, а не
    через 90 с, и отказы ему пишутся в журнал как Information.

23. Время по сумме и исправление пополнения (D-90, D-91), пока вне контракта: необязательное `amount` в
    `AdminQuoteRequest` (и `sessionId`), `AdminOpenSessionRequest`, `AdminSessionTarget` (и в теле посадки гостя),
    `409 conflict amountTooLow {minutes, total}` у этих операций; `POST /admin/wallet/topup/cancel` с ответом
    `{cancelled, balance, topUp, expectedCash}`; вид ленты `topUpCancel` и `voided` у пополнения; `AdminShiftTotals
    .topUpCancels`/`topUpCancelCount`; `AdminControlReport.corrections`, `AdminStaffSummary.topUpCancels`/`topUpCancelled`.
    Схемы открыты, проверки ответов не задеты; действие журнала `topUpCancel` в `AdminAuditAction` не добавлено.

### 12.3 Вопросы владельцу (только то, что без него не решить)

| ID | Вопрос | Умолчание до ответа |
|---|---|---|
| Q-1 | Нужен ли отдельный бонусный карман (бонусы не возвращаются и не выводятся, тратятся после основного)? | Решено владельцем: D-106 — отдельный счёт, только на время, тратится первым |
| Q-2 | Может ли постоплата уходить в минус, и насколько (кредитный лимит постоянного клиента)? | D-10: 0, остановка. Касса, часть 2 (D-31): владелец включает долг в консоли — `limits.memberDebtLimit`; по умолчанию выключен |
| Q-3 | Защищаться ли в v1 от повтора неидемпотентных запросов (`ReplayMode=Reject`)? | D-4: нет, только лог |
| Q-4 | Принимать ли офлайн-сеанс по одному токену агента (иначе сеансы, начатые при офлайн-входе, теряются)? | D-11: да |
| Q-5 | Откуда берётся каталог игр: JSON вручную, библиотека club-server или редактор в кассе? | D-14: JSON |
| Q-6 | ~~Нужен ли в v1 «вызов администратора» (тогда нужно окно тикетов в кассе и required `/support/call-admin`)?~~ **Отвечено: да, касса, часть 3 (D-62..D-64).** Включён при развёртывании; владелец выключает в «Клуб → Разделы для игроков» | D-62: включён |
| Q-7 | ~~Где разворачиваем?~~ **Отвечено: Railway (D-23).** Открыто: домен кассы и API, тариф Railway (для бэкапов volume нужен Pro) | `*.up.railway.app` до выбора домена |
| Q-8 | Связывать ли ПК с club-server (фаза 2): добавит ли владелец в club-server read-only эндпоинт и токен для списка машин? | v1: хранится только MAC |
| Q-9 | Промокод — один раз на клиента? | D-15: да |
| Q-10 | ~~Лимит неверных PIN `adminLogin` считается по IP, а игроки выходят в интернет с того же публичного IP клуба, что и касса: 5 неверных PIN от любого игрока на 5 мин блокируют вход всем кассирам (выданные токены продолжают работать). Варианты: пропускать консоль, уже входившую раньше (метка устройства); считать неудачи ещё и по сотруднику~~ **Решено (D-76, 2026-10-12):** метка устройства — браузер, где уже входили, считается отдельно; клубные лимиты 30 за 24 ч для новых и для доверенных браузеров | D-76 |
| Q-11 | `adminTopUp.method`: сервер принимает только `cash`/`card`/`payme`/`click`/`uzum` (CHECK в M0002), контракт — любую строку до 16 символов (`cash` → `topUpCash`, остальное → `topUpOther`). Любой кассир может провести безналичное пополнение: оно не меняет `expectedCash` и ни с чем не сверяется. Варианты: безналичное только владельцу; обязательный номер платежа; сузить контракт до списка | Как сейчас: 5 способов, любой кассир |
| Q-12 | ~~`getUpdateManifest` принимает только токен агента~~ Решено 2026-11-16: сервер хранит выпуски сам (UPDATES.md §8.1); `getUpdateManifest` принимает токен агента и `publishToken` (`Updates:PublishToken`), `publishUpdateManifest` реализован; ПК получает выпуск только при включённом владельцем автообновлении, иначе кнопкой «Обновить» в админке | Сделано |
| Q-13 | Бонус правила `sessionStarted`/`visitCount` начисляется один раз на id сеанса, поэтому кассир может «нафармить» бонусные деньги: открыть предоплаченный сеанс подельнику и завершить его через минуту с возвратом почти всей суммы (постфактум видны только флаги `earlyEnd`/`earlyEnds`). Варианты: отложить бонус, пока сеанс не отработал хотя бы минимум минут тарифа; забирать бонус назад, когда сеанс завершён досрочно с возвратом; разрешить бонус только для `topupAtLeast` | Как сейчас: риск задокументирован |
| Q-14 | `GET /admin/club` показывает кассиру полные адреса вебхуков (часто с секретным токеном в пути или query), а исходящие POST вебхуков не подписаны — кассир может прочитать адрес и подделать уведомления владельцу. Варианты: маскировать `webhooks[].url` для не-владельцев; добавить секрет подписи на вебхук и заголовок `X-ClubShell-Signature` (HMAC; нужна правка контракта) | Как сейчас: адрес виден, подписи нет |
| Q-15 | У денежных настроек только нижние границы (промокод `usesLeft`/`value`, цены `weekdayPct`/`holidayPct`, суммы правил, `stock.lowAt`): значения выше int32 дают 500 при сохранении настроек, огромные проценты — «завернувшиеся» цены, а `Pricing.Total` и `Ledger.PostAsync` считают без `checked`. Вводит только владелец. Варианты: добавить верхние границы в проверку настроек и `checked`-арифметику в `Pricing.Total` и `Ledger.PostAsync` | Как сейчас: без верхних границ |
| Q-16 | ~~Seed-политика требовала `anticheat.required = [eac, vanguard]` для каждого запуска игры с античитом: на ПК без загруженного Vanguard не запускались и игры EAC, BattlEye, FACEIT~~ **Решено владельцем 2026-10-11:** в seed `required = []`, каждая игра проверяет только свой античит; D-74 на таком ПК скрывает только игры с Vanguard | `required = []` (seed переписывает политику клуба при старте сервера, `ClubSeeds`) |

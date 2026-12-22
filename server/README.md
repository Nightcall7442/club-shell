# ClubShell Central Server

Центральный сервер клуба: REST `/api/v1/*` для агента, игрока (через агента) и кассы, WebSocket `/ws/agent`.
Заменяет `tools/MockServer` в продакшене. Дизайн и план срезов — [`docs/server/DESIGN.md`](../docs/server/DESIGN.md);
провод задаёт контракт `deepunites/club-contracts`, его копия лежит в [`contracts/`](contracts).

Состояние: **срезы S0–S6** — скелет и аутентификация (S0), агенты и WS hub (S1), игрок, сеансы, биллинг, кошелёк (S2),
игры, обновления, ПК (S3), касса (S4, S5), образ, compose, Railway и smoke в CI (S6). Развёртывание — раздел
[«Docker и развёртывание»](#docker-и-развёртывание).

- Реализованы 8 операций агента: `register`, `refresh`, `heartbeat`, `sendTelemetry`, `getConfig`, `getPolicies`,
  `getCommands`, `ackCommand`, и канал `/ws/agent` (рукопожатие, ping/pong, очередь команд с ack по WS и REST,
  7 событий агента).
- S2: 18 операций игрока — `login`, `startQrLogin`, `getQrLoginStatus`, `guestLogin`, `logout`, `getUser`, `updateUser`,
  `getUserStats`, `getUserAchievements`, `getUserLoyalty`, `getCurrentSession`, `createSession`, `pauseSession`,
  `resumeSession`, `endSession`, `extendSession`, `postSessionEvents`, `getTariffs` — и сверх контракта
  `GET /wallet/{userId}/balance` (`getBalance`), история кошелька `GET /wallet/{userId}/transactions` (`getTransactions`:
  новые первыми, страницы по 50 до 200, фильтры `type`/`from`/`to`) и `/users/{userId}/game-settings` (список → `{items:[]}`, `DELETE` → 204,
  остальные game-settings → 501). Пуши `sessionUpdated`, `walletUpdated` (`userRevoked` — с кассой в S4: `logout`
  самого ПК его не шлёт).
- Игрок и ПК (docs/SERVER_API.md §2.3, §4.3–§4.5): токен игрока не может то, что делает касса — `pauseSession`/`resumeSession`
  всегда `403 staffOnly`, `endSession` с токеном игрока только `user`/`idle`/`timeUp`/`agentRestart` (без возврата),
  `admin`/`error` — `403 staffOnly` (свои завершения агент шлёт без токена игрока). Вход игрока выводит его со всех других
  ПК (`userRevoked signedInElsewhere`); открытый сеанс на другом ПК — `409 activeSessionElsewhere`, с `endElsewhere: true`
  он завершается как выход там. Токен игрока скользящий: каждый heartbeat ПК с открытым сеансом игрока продлевает его на
  12 ч. Сверх контракта: `POST /sessions/quote` (цена старта, как у `createSession`), `POST /users/{userId}/pin/verify`
  (PIN разблокировки на сервере, неверные PIN — в общий лимит с паролем), флаг `pinSet` в `User.flags`. Офлайн-сеанс,
  завершённый задним числом, считается до его `endedAt`.
- S3: `getGames` (страницы до 1000, скрытые исключены, порядок владельца, ETag `"g<catalogVersion>-<hash>"` с
  `lastPlayedAt` игрока), `getGame`, `sendLaunchReport` (повтор из офлайн-очереди хранится один раз), `getUpdateManifest`
  (`204`, пока владелец не включил автообновление — ниже), `getPc` (`hwid` только своего ПК) и сверх контракта `POST /anticheat/report` (204).
  Каталог — из `data/games.json` (`Catalog:GamesSeedPath`, массив контрактных `Game` + `settingsPaths`): upsert по id при
  старте, пропавшие — soft delete, изменение поднимает `catalogVersion`. Нет файла — каталог не трогается.
- S4: 17 операций кассы — вход по PIN (`adminLogin`/`Logout`/`Me`; PIN хранится как HMAC с pepper из
  `data/pin-pepper.key`, токен скользящий 12 ч / абсолютный 7 д, лимиты неверных PIN в базе — D-76, ниже; `ck_…` из
  `clubs.api_key` = владелец), карта (`adminOverview`, `adminPcs`, `adminAddPc`/`UpdatePc`/`DeletePc` — одобрение ПК
  через `maintenance:false`), сеансы и деньги (`adminOpenSession`/`Extend`/`End`, `adminTopUp` с бонусом `bonusTiers`,
  `adminQuote` — та же `SessionService`/`Pricing`/`Ledger`, что у киоска), команды ПК (`adminCommand`: ack до
  `Agents:AckWaitSec`, офлайн → `agentOffline`), смена (`adminShift`/`OpenShift`/`CloseShift`, X/Z по `shift_id` строк
  леджера, `expectedCash` = открытие + наличные пополнения). Журнал действий — `audit_entries` (append-only). CORS только
  для `/api/v1/admin/*` и `Cors:AllowedOrigins`. `PcStatusWorker` пишет `pcOffline` в `telemetry_events`. Первый старт с
  пустой `staff` создаёт владельца с `Club:OwnerPin` (пусто — случайный PIN в файле `data/owner-pin.txt`, в логе только путь,
  D-77).
- S5: 27 операций кассы, часть 2 — персонал (`adminStaff`/`AddStaff`/`UpdateStaff`; последний активный владелец не
  отключается), клиенты (`adminClients` … `adminClientTransactions`; `adminRedeemPromo` — атомарно и раз на клиента), тарифы,
  товары и остатки (вебхук `lowStock`), настройки клуба (`adminSettings`/`SaveSettings` по JSON Schema контракта,
  `refreshConfig` подключённым ПК), ключ API (`ck_…`: HMAC под pepper + запечатанная копия для владельца), игры
  (`adminGames`, сверх контракта `PATCH /admin/games/{id}`), здоровье ПК (`adminHealth`, тикеты, автообслуживание), контроль
  (`adminControl`, 7 флагов) и отчёты (`adminReports`). Воркеры `HealthWorker`, `ClubTickWorker` (автоматизация),
  `WebhookWorker` (защита от SSRF, 3 повтора), `MaintenanceWorker`.
- Вход персонала на ПК (сверх контракта): `POST /agents/{pcId}/staff/verify` — PIN сотрудника с экрана блокировки, прежде чем
  агент пустит его в свою учётную запись Windows; владелец всегда, кассир — с отметкой `pcService` (`/admin/staff`,
  миграция M0018); вход пишется в журнал как `pcCommand` · `serviceSignIn`; неверные PIN — в лимиты кассы, по ПК.
- Обновления ClubShell (UPDATES.md §8.1): сервер хранит выпуски сам — издатель (`publish.ps1 -Target Http`, токен
  `Updates__PublishToken`) загружает пакеты `PUT /<channel>/<version>/<file>` и манифест `POST /api/v1/updates/<channel>/manifest`
  (`publishUpdateManifest`; без токена — `501`); агент скачивает пакет со своим токеном. Владелец в админке («Обновления
  ClubShell», `/admin/updates`): «Обновить» — команда `update` подключённым ПК, которые отстают (свободный ставит сразу,
  занятый — после сеанса), и «Обновлять автоматически ночью» (`clubs.auto_update`, по умолчанию выключено: тогда
  `getUpdateManifest` отвечает `204`, а `updates.enabled` в конфиге агента — `false`).
- Остальные 22 операции контракта отвечают `501` (в том числе `topup-intent`: платёжного провайдера нет, игрок пополняет
  счёт на кассе) (кассиру на owner-only из них — сначала `403 ownerOnly`).
- Деньги (DESIGN §4.3, §5): единственная точка записи — `Wallet/Ledger.cs` (строка кошелька под `FOR UPDATE`,
  append-only `ledger_entries` с `balance_after`; `wallets.main_balance` — кеш суммы леджера). Цена — одна функция
  `Sessions/Billing/Pricing.cs`: день недели и праздники в зоне клуба, лучшая из скидок группы, уровня лояльности и
  happy hour, half-up до целого сума. Правила покупки §5.2, возврат пропорционально оплаченному, постоплата по
  замороженной цене, офлайн-реплей по одному токену агента с overdraft, поздние события с дедупликацией —
  `Sessions/SessionService.cs`.
- `Idempotency-Key` обязателен на `POST /sessions`, `/extend` и `/events`; повтор отдаёт сохранённый ответ с
  `Idempotent-Replayed: true`. Гонку открытия сеанса решают частичные уникальные индексы (`409 sessionAlreadyActive`).
- `SessionTickWorker` (раз в `Sessions:TickMs`, advisory lock `CSSess`, только при `Workers:Enabled`): `ending` →
  бесплатная грация → `timeUp` и команда `endSession` агенту; постоплата останавливается по средствам (D-10); сеанс
  офлайн-ПК не трогается до 240 мин тишины; resync-пуш `sessionUpdated` каждые `Sessions:ResyncSec`.
- `Seed:Dev` (Development и тесты): тарифы Standard 12 000 сум/ч, VIP, «Night Pack (5h)», группы клиентов
  (staff −50 %, student −15 %, …), демо-игроки alisher / dilnoza / bekzod (пароль `demo`, карты CARD-0001..0003) с
  балансом строками леджера; id — как у мока. Персонал: владелец 0000, «Кассир Азиз» 1111; зоны зала и бонусы пополнения
  как у мока.
- Регистрация строгая (D-7): новый ПК получает `403 forbidden`, `details.reason = pendingApproval`, `details.pcId`, пока
  владелец его не одобрит (`PATCH /admin/pcs/{pcId} {maintenance:false}`). `Club:AutoApprovePcs=true` — только для dev
  и тестов.
  Неизвестный HWID с MAC живого ПК клуба (замена диска) создаёт ПК в ожидании с номером и именем старого места.
- Перерегистрация одобренного ПК (D-78): агент 1.0.18 подписывает её прежним `signingSecret`, и тогда секрет сохраняется.
  `Agents:RegisterProof`: `audit` (по умолчанию) — без подписи как раньше, плюс Warning «re-registered without a valid
  proof»; `enforce` — без подписи `403 pendingApproval` и ничего не меняется, кроме окна владельца (`maintenance:true`,
  `Agents:ReenrollWindowMin` = 60 мин, только офлайн-ПК); `off` — подпись не смотрится. Переход: сервер с `audit` → агент
  1.0.18 на пилотном ПК (после ночи в его журнале «Stored agent tokens refreshed», в логе сервера по нему ни «registered», ни
  предупреждения) → 1.0.18 на всех ПК → когда все одобренные ПК на 1.0.18+ и предупреждений нет несколько дней,
  `Agents__RegisterProof=enforce` и перезапуск (откат — снова `audit`, данные не меняются). Пока хоть один ПК на старом агенте,
  `enforce` не включать: тот ждал бы окна владельца после каждого включения. Переустановка ПК при `enforce` —
  `docs/server/PILOT.md` §3.
- Refresh-токен одноразовый; повтор использованного отзывает все токены ПК (`401 reused`), WS закрывается `4401`.
- Политика ПК берётся из `data/policy.json`, а если его нет — из `config/policies.example.json` (копируется в
  `seed/`). Изменённый seed при старте поднимает `policyVersion`.
- Команды лежат в `agent_commands` и доставляются при подключении и через REST; `pendingCommands` в heartbeat не
  считает команды, уже отправленные по живому WS за последние 5 мин (N1).
- Один инстанс на базу: при старте берётся `pg_try_advisory_lock('CSHub')` (при `Workers:Enabled`); занят — сервер
  не стартует.
- Все 102 операции контракта смаплены: нереализованные отвечают `501` с `error.code = notImplemented`, никогда `404`. Перед 501
  проверяется аутентификация в режиме операции (`club` / `agent` / `user` / `staff`, DESIGN §3.1). Режим `user`
  проверяет токен игрока (живой, привязан к ПК токена агента, иначе `401 userToken` с `problem`); режим `staff` — живой
  токен персонала или `ck_` (иначе `401 invalid`).
- Подпись запросов агента (HMAC, окно ±300 с) проверяется всегда; повтор подписи только журналируется (D-4).
- Неизвестный маршрут `/api/v1/*` → `404 notFound`, `details.route`.
- `GET /health` → `200 {"status":"ok"}`.
- При старте: миграции под advisory lock, создание сети и клуба из `Club:*` (один клуб на развёртывание).

## Структура

```
server/
  ClubShell.Server.sln        сервер + тесты (+ src/ClubShell.Contracts, src/ClubShell.Core — реальный агентский клиент для тестов)
  Dockerfile                  образ (контекст сборки — корень репозитория), Dockerfile.dockerignore
  compose.yaml, .env.example  postgres:18 + сервер для запуска одной командой
  railway.toml                конфигурация сервиса Railway
  contracts/                  вендорный контракт: openapi.yaml, asyncapi.yaml, openapi.json, asyncapi.json, REF
  scripts/sync-contracts.ps1  обновление contracts/ из club-contracts
  scripts/smoke.sh            smoke запущенного сервера: /health, регистрация ПК, подписанный heartbeat
  src/ClubShell.Server/       ASP.NET Core minimal API, net10.0
  tests/ClubShell.Server.Tests/  xunit + WebApplicationFactory + временная база PostgreSQL
```

## Запуск локально

Нужны .NET SDK 10 (`global.json`) и PostgreSQL 18.

```powershell
createdb -h localhost -p 5432 -U postgres clubshell_dev   # один раз: сервер создаёт схему, но не базу
$env:ConnectionStrings__Club = 'Host=localhost;Port=5432;Database=clubshell_dev;Username=postgres;Password=...'
dotnet run --project server/src/ClubShell.Server
```

`dotnet run` берёт профиль `Properties/launchSettings.json`: окружение `Development`, `http://localhost:5209`. В нём
ключ регистрации агента — `dev-club-key` (`appsettings.Development.json`). Секреты
(`ConnectionStrings__Club`, `Club__EnrollmentKey`, …) задаются переменными окружения, не в `appsettings.json`.
Если задана переменная `PORT`, сервер слушает `http://0.0.0.0:$PORT` (так порт передаёт Railway).

При первом старте сервер создаёт ключ подписи JWT агента `data/jwt-signing-key.pem` (относительно content root).
Каталог `data/` в git не попадает; в продакшене это volume. Ротация ключа — заменить файл и перезапустить сервер:
агенты один раз обновят токен.

## Docker и развёртывание

Образ собирается из **корня репозитория** (сервер берёт `src/ClubShell.Contracts` и `config/`):

```bash
docker build -f server/Dockerfile -t clubshell-server .
```

Многоэтапная сборка `mcr.microsoft.com/dotnet/sdk:10.0` → `aspnet:10.0`; процесс идёт от пользователя `app` (не root), слушает
8080 (при заданном `PORT` — его). Каталог `/app/data` (ключ JWT, pepper PINов, seed-JSON) отдаётся под volume; `VOLUME` в
Dockerfile нет намеренно: Railway его не принимает. В образ не попадают `appsettings.Development.json` и `launchSettings.json`.

### docker compose

```bash
cp server/.env.example server/.env        # POSTGRES_PASSWORD, CLUB_ENROLLMENT_KEY, CORS_ORIGIN
docker compose -f server/compose.yaml up -d --build
curl http://localhost:8080/health          # {"status":"ok"}
```

`server/compose.yaml`: `postgres:18` (volume `pgdata` монтируется в `/var/lib/postgresql`: у образов PostgreSQL 18 кластер лежит
в подкаталоге версии) и сервер (volume `data` в `/app/data`), у обоих healthcheck. Один экземпляр сервера на базу (D-20).

Smoke — то же самое делает CI (job `docker-smoke`): `/health`, регистрация ПК и подписанный heartbeat агента.

```bash
CLUB_KEY=<CLUB_ENROLLMENT_KEY> bash server/scripts/smoke.sh http://localhost:8080
```

Сервер должен работать с `Club__AutoApprovePcs=true` (иначе регистрация отвечает `403 pendingApproval` — так задумано); нужны
`curl`, `openssl`, `jq`.

### Reverse proxy

- TLS завершает прокси, сервер слушает HTTP. Прокси **не переписывает путь** (`/api/v1/*` и `/ws/agent` уходят как есть) и
  пропускает WebSocket upgrade (`Upgrade`, `Connection`); таймаут простоя WS — не меньше минуты (сервер шлёт ping раз в 20 с).
- Адрес клиента (по нему считаются неверные PIN браузеров, которым клуб ещё не доверяет, D-76): либо `Proxy__ClientIpHeader=X-Real-IP`, либо список доверенных
  прокси `Proxy__Trusted__0=<CIDR>` (тогда читается `X-Forwarded-For` / `-Proto`). Включайте только если сервер доступен
  исключительно через этот прокси и тот перезаписывает присланный клиентом заголовок; иначе клиент подставит любой адрес сам.

### Неверные PIN кассы (D-76)

Неудачи входа хранятся в базе (`staff_login_failures`), поэтому перезапуск и деплой их не сбрасывают. Верный PIN счётчик не
обнуляет; пока лимит исчерпан, отказ (`429 rateLimited`, `details.retryAfterSec`, `details.scope`, `Retry-After`) получает и
верный PIN.

- **5 за 15 мин с одного источника** — `scope=source`. Источник — браузер, которому клуб доверяет (в нём входили с верным PIN за
  последние 60 дней; касса шлёт свой `deviceId`), иначе IP (IPv6 — /64).
- **30 за сутки со всех браузеров, которым клуб не доверяет**, — `scope=club` для всех таких браузеров клуба. Кассы, где уже
  входили, работают: игрок в Wi-Fi клуба или перебор с сотни адресов не закрывают смену.
- **30 за сутки со всех доверенных браузеров** — `scope=trusted`: кассир не обойдёт лимит, заводя новые браузеры. Исчерпанный
  лимит закрывает вход всем доверенным браузерам клуба, кассам тоже, до суток; новый браузер (окно инкогнито) при этом входит,
  пока не исчерпан лимит новых.
- Доверие браузеру снимается, когда сотрудника, входившего в нём последним, отключают или ему меняют PIN (и при сбросе PIN
  платформой): уволенный кассир или вор PIN перебирает в лимите новых браузеров. Общая касса снова доверенная после
  следующего верного входа с неё.
- Срабатывание клубного лимита (раз за окно): вебхук `suspicious` клуба и ошибка в Sentry — id клуба и счётчики, без PIN и адресов.
- Снять раньше: подождать окно или войти с кассы, где уже входили (при `scope=trusted` — с нового браузера); в крайнем
  случае в базе `DELETE FROM staff_login_failures WHERE club_id = '<id клуба>';`.
- Настройки: `RateLimit__PinAttempts` / `PinWindowSec` / `PinClubAttempts` / `PinClubWindowSec` / `PinTrustedAttempts` /
  `PinDeviceTrustDays`; `0` у клубных лимитов их выключает.

### Секреты и ротация

| Что | Где | Ротация |
|---|---|---|
| Ключ подписи JWT агента | `data/jwt-signing-key.pem` (создаётся при первом старте) | заменить файл и перезапустить: агенты один раз обновят токен |
| Pepper PINов и паролей | `data/pin-pepper.key` | **не менять**: без него все PIN персонала и пароли клиентов недействительны |
| Ключ регистрации агентов | `Club__EnrollmentKey` | новый ключ в `Club__EnrollmentKey`, старый в `Club__PreviousEnrollmentKey`; раздать агентам; убрать старый |
| Ключ API `ck_…` | хеш в базе, показывается владельцу в кассе | `adminRotateApiKey`: старый ключ недействителен сразу |
| PIN владельца | первый старт: `Club__OwnerPin` (4–8 цифр), пусто — случайный PIN в `data/owner-pin.txt` (0600, в логе только путь) | менять в кассе (`adminUpdateStaff`; прочие входы сотрудника закрываются); после смены файл удаляется при следующем старте, а `Club__OwnerPin` убрать из переменных. Если PIN мог утечь (например, пока лежал в `Club__OwnerPin`), после смены PIN сменить и ключ API: владелец читает `ck_` в кассе, смена PIN его не отзывает |
| Пароль PostgreSQL | `POSTGRES_PASSWORD` / переменные Railway | менять вместе со строкой подключения |

### Резервное копирование и восстановление

Копируйте **вместе**: базу PostgreSQL и каталог `data/`. Без `pin-pepper.key` PIN и пароли из базы не проверить; без ключа
JWT агенты один раз пройдут refresh. Восстановление: развернуть базу из копии, положить `data/` на volume, запустить сервер
(миграции добавят недостающее).

```bash
docker compose -f server/compose.yaml exec db pg_dump -U clubshell -Fc clubshell > clubshell.dump
docker compose -f server/compose.yaml cp server:/app/data ./data-backup
```

**Ночная копия базы вне Railway.** `.github/workflows/db-backup.yml` каждую ночь (03:30 по Ташкенту) снимает `pg_dump` через
публичный TCP-прокси Railway, шифрует его AES-256 (gpg, по паролю) и хранит артефактом 90 дней. Нужны секреты репозитория
`RAILWAY_DATABASE_URL` (значение `DATABASE_PUBLIC_URL` сервиса Postgres) и `BACKUP_PASSPHRASE` (длинный случайный пароль; без него
копию не открыть — храните его в менеджере паролей вместе с копией `data/pin-pepper.key`). Без секретов задача только
предупреждает. Учения по восстановлению: скачать артефакт и `server\scripts\restore-backup.ps1 -Path <файл>.dump.gpg` — он
расшифрует копию, развернёт её в локальный PostgreSQL (порт 5433, база `clubshell_restore`) и сверит каждый кошелёк с журналом.

### Railway (прод, EU West — Амстердам)

`server/railway.toml` задаёт сборку из Dockerfile, healthcheck `/health` и одну реплику. Настройки сервиса Railway: Root
Directory — корень репозитория, config path `/server/railway.toml`, автодеплой из `main` с «Wait for CI». Сервис с volume не
масштабируется и не деплоится параллельно: старый инстанс останавливается до старта нового (короткий простой на деплой;
агенты переподключаются сами, команды лежат в БД).

Чек-лист первого деплоя (нужны аккаунт Railway и домен клуба); порядок пилота на 1–2 ПК с приёмкой — [`docs/server/PILOT.md`](../docs/server/PILOT.md):

1. Проект Railway, регион EU West; сервис **PostgreSQL** в том же проекте.
2. Сервис из этого репозитория (Root Directory = корень, config path `/server/railway.toml`), реплик — 1.
3. Volume на `/app/data`. Если сервис не может писать в volume (Railway монтирует его от root, а процесс идёт от `app`),
   задать переменную `RAILWAY_RUN_UID=0`.
4. Переменные сервиса:
   - `ConnectionStrings__Club=Host=${{Postgres.PGHOST}};Port=${{Postgres.PGPORT}};Username=${{Postgres.PGUSER}};Password=${{Postgres.PGPASSWORD}};Database=${{Postgres.PGDATABASE}}`
   - `ASPNETCORE_ENVIRONMENT=Production`
   - `Proxy__ClientIpHeader=X-Real-IP`
   - `Club__EnrollmentKey=<случайная строка>`, `Club__TimeZone=<зона клуба>`. `Club__OwnerPin` не задавать: сервер сам создаст
     владельца со случайным PIN и запишет его в volume, в логе будет только путь `/app/data/owner-pin.txt`. Прочитать PIN —
     `railway ssh -- cat /app/data/owner-pin.txt` (CLI попросит один раз добавить SSH-ключ; токен проекта ключи не добавляет),
     войти и сменить PIN в кассе; файл удалится при следующем старте. Если PIN всё же задан переменной (4–8 цифр, иначе сервер не
     стартует), после первого входа сменить его в кассе и удалить переменную: пока она совпадает с PIN владельца, каждый старт
     пишет об этом предупреждение (без самого PIN).
   - `Cors__AllowedOrigins__0=<origin кассы>`
   - `Sentry__Dsn=<DSN проекта Sentry>` — по желанию: без неё сервер работает как раньше, ошибки не отправляются. Репозиторий
     открытый, поэтому DSN только в переменной, не в `appsettings.json`; вставлять без кавычек. Ошибка в DSN не роняет
     сервер: он стартует без Sentry и пишет в лог «Sentry is off: …». Что уходит в Sentry и что вычищается — D-72.
     Бесплатный план Sentry — 5 000 ошибок в месяц: сервер шлёт одну ошибку каждого вида в час, а в настройках проекта
     Sentry стоит проверить, что включена Spike Protection.
5. Проверить, что край Railway перезаписывает присланный клиентом `X-Real-IP` (от этого зависят лимиты неверных PIN, D-76):
   один неверный PIN с известного публичного адреса и с поддельным `X-Real-IP` — строка лога `Wrong staff PIN from <IP>` должна
   показать настоящий публичный адрес, а не поддельный и не адрес прокси (приватный или `100.64.x`). Опыт с 6 поддельными
   заголовками (5×401, потом 429) этого не доказывает: так же выглядит и случай, когда все клиенты считаются по адресу прокси.
6. Домен: сертификат Railway на `*.up.railway.app` или CNAME домена клуба; `https://<домен>/health` → 200.
7. `ServerUrl` в MSI агента — этот адрес; ключ регистрации — `Club__EnrollmentKey`. Первый ПК ждёт одобрения владельца в кассе.
8. Включить автоматические бэкапы volume у PostgreSQL и у `/app/data` (тариф Pro).

### Зависания базы и блокировки (D-121)

Сервер ставит каждому соединению пула `lock_timeout = 5s` и `statement_timeout = 25s` (`Database:LockTimeoutMs` /
`StatementTimeoutMs`, в `Options` строки подключения; `-1` — не задавать, например за PgBouncer, который не принимает startup
options). Запрос, который ждал блокировку дольше, отвечает `503 serverUnavailable` (`Retry-After: 2`), агенты его повторяют; в
лог сервера (не чаще раза в 30 с) пишется `Database stall (lockTimeout|statementTimeout) at …` со списком «кто кого ждёт»
(`waiting pid … <- blocked by pid … (application_name, состояние, возраст транзакции): запрос`) и транзакций старше 5 с. Каждое
соединение сервера подписано `application_name = clubshell/<окружение:сервис Railway>/<деплой>`.

На Postgres Railway (один раз, от `postgres`; переживает рестарт):

```sql
ALTER SYSTEM SET log_lock_waits = on;          -- в лог Postgres: «process N still waiting for ShareLock … after 1000 ms», кто держит
ALTER SYSTEM SET deadlock_timeout = '1s';      -- через сколько писать это (и проверять deadlock)
ALTER SYSTEM SET idle_in_transaction_session_timeout = '60s';  -- брошенная открытая транзакция не держит строки вечно
ALTER SYSTEM SET log_min_duration_statement = '2s';            -- медленные запросы в лог
ALTER SYSTEM SET log_checkpoints = on;         -- уже включено с PG 15; строки «checkpoint complete … write=… sync=…»
SELECT pg_reload_conf();
```

Во время зависания (Railway → Postgres → Data/Query или `railway connect Postgres`):

```sql
-- кто кого ждёт
SELECT w.pid, now() - w.query_start AS waited, w.wait_event_type, w.wait_event, left(w.query, 120) AS waiting,
       b.pid AS blocker, b.application_name, b.state, now() - b.xact_start AS blocker_tx_age, left(b.query, 200) AS blocker_query
FROM pg_stat_activity w CROSS JOIN LATERAL unnest(pg_blocking_pids(w.pid)) bp(pid) JOIN pg_stat_activity b ON b.pid = bp.pid;
-- длинные транзакции и чем заняты все соединения
SELECT pid, application_name, client_addr, state, now() - xact_start AS tx_age, wait_event_type, wait_event, left(query, 200)
FROM pg_stat_activity WHERE datname = current_database() ORDER BY xact_start NULLS LAST;
-- сколько соединений от каждого экземпляра сервера (два разных clubshell/… — два сервера на одной базе)
SELECT application_name, client_addr, count(*) FROM pg_stat_activity GROUP BY 1, 2 ORDER BY 3 DESC;
```

Если ожидания `wait_event_type` — `IO`/`LWLock` (`WALWrite`, `DataFileRead`), а `pg_blocking_pids` пуст, это не блокировки, а
диск/CPU базы: смотреть метрики Postgres в Railway и строки `checkpoint complete` (большие `write=`/`sync=` секунды). Убить
зависшую транзакцию: `SELECT pg_terminate_backend(<pid>)`.

**Один сервер на базу.** Фоновые задачи и WebSocket-хаб работают только в экземпляре, который держит `CSHub`; второй ждёт
до 90 с и не стартует (Critical в логе с тем, кто держит). Если держащее соединение порвалось, задачи сразу останавливаются,
блокировка берётся заново, а если её успел взять другой экземпляр — этот останавливается. Держатель раз в минуту пишет
`A second ClubShell server is connected to this database: …`, если видит чужой `clubshell/…`. Два окружения/сервиса Railway
(например «clubshell / production» и «production») с одним `DATABASE_URL` — так быть не должно: у второго удалить переменную
базы или сам сервис.

Файлы обновлений агента (MSI) сервер не раздаёт: когда `getUpdateManifest` перестанет отвечать 204, MSI лежат в GitHub Releases
или S3, сервер отдаёт только манифест (лимит HTTP-запроса Railway — 15 минут).

## Тесты

Тесты создают для каждого класса временную базу `clubshell_test_<guid>` и удаляют её в конце. Строка подключения
администратора берётся из `CLUBSHELL_TEST_PG` (по умолчанию `Host=localhost;Username=postgres`):

```powershell
$env:CLUBSHELL_TEST_PG = 'Host=localhost;Port=5433;Username=postgres;Password=...'
dotnet build server/ClubShell.Server.sln -warnaserror
dotnet test server/ClubShell.Server.sln
```

Каждый ответ `/api/v1/*` в тестах проходит через `ContractValidatingHandler`: статус должен быть объявлен в контракте
(501 допускается всегда), тело — соответствовать схеме из `contracts/openapi.json`. Кадры WS проверяются по сообщениям
`contracts/asyncapi.json`. `AgentHarness` гоняет настоящий `ServerClient` и `RealtimeClient` из `src/ClubShell.Core`;
WS-тесты поднимают Kestrel на `127.0.0.1` со случайным портом. Классы тестов S2 наследуют `LedgerCheckedTest`: после
каждого теста проверяется инвариант `SUM(ledger_entries.amount) = wallets.main_balance`. Тик сеансов тесты вызывают
напрямую (`SessionTickWorker.RunOnceAsync`) с `FakeClock` фикстуры.

CI: job `server` в `.github/workflows/server.yml` (ubuntu, сервис `postgres:18`) и job `docker-smoke` (образ, compose, `scripts/smoke.sh`).

E2e кассы против этого сервера (DESIGN §10.c; job `e2e-admin-real`): пустая одноразовая база и

```powershell
$env:ADMIN_SERVER = 'real'
$env:ADMIN_SERVER_DB = 'Host=localhost;Port=5433;Database=clubshell_e2e_x;Username=postgres;Password=...'
pnpm --filter @clubshell/shell-e2e exec playwright test --project admin   # PW_CHANNEL=chrome, если bundled Chromium не стартует
```

Playwright сам запускает `dotnet run` (Development, `Seed:Dev`, CORS для `:1431`) и кассу.

## Конфигурация

Все ключи и значения по умолчанию — таблица в DESIGN §2.5. Используются: `ConnectionStrings:Club`,
`Database:MigrateOnStart` / `LockTimeoutMs` / `StatementTimeoutMs` / `MigrationLockTimeoutMs`, `Contracts:OpenApiPath`, `Auth:Issuer` / `Audience` / `SigningKeyPath` /
`AgentTokenMinutes` / `RefreshTokenDays` / `SignatureWindowSec` / `UserTokenHours` / `PepperPath` / `OwnerPinPath` /
`StaffTokenSlidingHours` / `StaffTokenAbsoluteDays`, `Club:Name` / `TimeZone` / `EnrollmentKey` / `PreviousEnrollmentKey` / `AutoApprovePcs` /
`OwnerPin` / `OfflineLogin` / `GuestLogin`, `Realtime:PingSec` / `PongTimeoutSec` / `MaxFrameBytes`, `Agents:HeartbeatSec` /
`OfflineAfterSec` / `CommandTtlMin` / `AckWaitSec` / `RegisterProof` / `ReenrollWindowMin`, `RateLimit:PinAttempts` / `PinWindowSec` /
`PinClubAttempts` / `PinClubWindowSec` / `PinTrustedAttempts` / `PinDeviceTrustDays`, `Cors:AllowedOrigins`, `Sessions:GraceSec` /
`MaxOfflineMinutes` (уходят в конфиг агента) / `TickMs` / `ResyncSec`, `Catalog:PolicySeedPath` / `GamesSeedPath`, `Workers:Enabled`, `Seed:Dev`, `Proxy:Trusted` / `ClientIpHeader`, `Sentry:Dsn`
(и остальные ключи `Sentry:*` SDK, кроме приватности и Sentry Logs — их задаёт код; без DSN Sentry не подключается),
переменная окружения `PORT`.

Скидки и календарь цены (`pricing`, `groups`, `happyHours`, `loyalty`, `limits`) читаются из `clubs.settings` — документа
`AdminClubSettings`, который пишет `PATCH /admin/club` (S5). Пока ключа нет, правила нет: каждый день 100 %, без скидок,
комендантский час для младше 18 лет с 22:00 до 06:00.

`pcs.signing_secret` (HMAC-ключ подписи агента) хранится открытым: подпись симметрична (DESIGN §3.2). Резервные копии
базы нужно защищать как секрет.

`Proxy:ClientIpHeader` (Railway: `X-Real-IP`) включайте, только если сервер доступен исключительно через этот прокси:
иначе клиент подставит любой адрес сам.

### Суперадминка: несколько клубов на одном сервере

Один сервер держит несколько клубов (сверх контракта, `/api/v1/platform/*`). Включается секретом
`Platform__AdminKey` — случайная строка от 24 символов; без него маршруты отвечают `404`, как будто их нет.

- **Страница:** касса по адресу `/platform` (например `https://<касса>/platform`). Вход — ключ суперадмина; он хранится только
  до закрытия вкладки.
- **Что умеет:** создать клуб (название, код, часовой пояс, владелец с PIN) — сервер выдаёт ключ для ПК этого клуба, показывает
  его один раз; новый ключ для ПК (прежний работает до следующей смены); добавить владельца; задать владельцу новый PIN (его
  прежние входы закрываются); выключить и включить клуб (сотрудники не входят, новые ПК не подключаются).
- **Код клуба.** PIN уникален только внутри клуба, поэтому касса спрашивает «Код клуба» (вводится один раз, запоминается на
  устройстве). Пока на сервере один клуб, код можно не вводить. Код первого клуба создаётся при старте и виден в суперадминке.
- **Первый клуб** создаётся из `Club:*`, как раньше; его ключ для ПК меняется через `Club__EnrollmentKey`, а не в суперадминке.
  Новый клуб получает данные из тех же seed-файлов (политика, игры, товары).
- **Установщик для клуба:** ключ из суперадминки вшивается так же, как в [`docs/server/PILOT.md`](../docs/server/PILOT.md)
  (`-p:DefaultClubApiKey=<ключ>`).

### Каталог игр и товаров

В контракте нет CRUD игр и товаров (DESIGN D-14), поэтому списки приходят из JSON-файлов, которые читаются при каждом старте:
`Catalog:GamesSeedPath` (по умолчанию `data/games.json`) и `Catalog:ProductsSeedPath` (`data/products.json`). Нет файла — каталог
остаётся как есть, то есть в новой базе пуст, и киоск показывает пустую библиотеку.

- **Игры** — массив контрактных `Game` (+ необязательный `settingsPaths`). Игра, которой нет в файле, скрывается, поэтому `id`
  должны быть постоянными. В одном клубе у строки `id` из файла, в остальных клубах сервера — свой, выведенный из клуба и `id`
  файла (то же с товарами, D-136). Пути настроек игрока и порядок задаются в кассе.
- **Свои игры клуба** (сверх контракта) — владелец добавляет, меняет и удаляет игры в кассе («Игры» → «Добавить игру»):
  `POST /admin/games`, `PUT /admin/games/{id}`, `DELETE /admin/games/{id}`. Игра с `exe` — полный путь к `.exe` на ПК
  (`G:\…` или `\\сервер\…`), с лаунчером — его код игры (Steam — номер из ссылки магазина, обложка тогда берётся из Steam).
  Ролик (`videoUrl`, необязательно) — прямая https-ссылка на файл `.mp4`/`.webm`: оболочка без звука крутит его за картинкой
  игры, пока игрок на ней задержался, и не играет его, пока идёт игра.
  Всё, что владелец тронул (добавил, изменил, удалил, задал пути настроек), помечается `games.origin = 'club'`: файл при
  следующем старте такую игру не перезаписывает, не восстанавливает и не скрывает.
- **Товары** — массив контрактных `Product`. Товар, который уже есть, остаётся таким, как его отредактировали в кассе
  (название, цена, остаток); товар файла, которого в файле больше нет, скрывается.
- **Товары кассы** (сверх контракта, касса, часть 3) — владелец заводит товар в «Магазин и склад» → «Новый товар»
  (`POST /admin/products`) и убирает в архив (`DELETE /admin/products/{id}`). Файл такие товары не скрывает и убранные в
  архив кассой не возвращает: без файла на сервере бар начинается с пустого списка, и меню заводится в кассе.
- **Стартовый набор** лежит в образе: `seed/games.example.json` (15 популярных игр; у игр Steam обложки с CDN Steam, у остальных
  обложек нет; ролики — трейлеры со страниц игр в Steam и официальные ролики Riot, у Fortnite, Minecraft, Warzone и CS 1.6 их нет) и `seed/products.example.json` (12 товаров с демонстрационными ценами и остатками). Включить:
  `Catalog__GamesSeedPath=seed/games.example.json` и `Catalog__ProductsSeedPath=seed/products.example.json` (в compose —
  `CATALOG_GAMES_SEED` и `CATALOG_PRODUCTS_SEED` в `server/.env`). Свой список — положить файлы в `data/` (volume) и вернуть
  значения по умолчанию. `exePath` игр с лаунчером `exe` и обложки не-Steam игр владелец задаёт сам.

## Сознательные отличия от мока

Мок остаётся dev- и e2e-сервером киоска (DESIGN §10.d). Здесь сервер ведёт себя иначе (S2; дополняется в S4/S5):

| Тема | Мок | Сервер |
|---|---|---|
| Цена киоска | база тарифа | одна функция `quote` с днём недели, праздниками и лучшей скидкой, как в кассе (§5.1) |
| Возврат при `admin`/`error` | по базовой цене за неиспользованные минуты | пропорционально фактически оплаченному, вниз до 100 тиёнов (§5.7) |
| Продление пакетом | `packagePrice` за любые минуты, зона и окно не проверяются | `package_minutes` принудительно, все правила §5.2 |
| `paused`/`resumed`/`extended`/`ended` в `/events` | только записываются | применяются в момент `at` (§5.12), `ended` рассчитывает сеанс |
| Офлайн-реплей `POST /sessions` | нужен токен игрока, отвечает 402 | хватает токена агента, overdraft вместо 402 (D-11) |
| Время вышло | завершение ровно в 0, в том числе у офлайн-ПК | `ending` + бесплатная грация, только онлайн; офлайн — после 240 мин тишины (D-12) |
| Постоплата | без лимита | с киоска — только участник и только с баланса (лимит долга 0): `402`, если нет средств на первую минуту, остановка на границе минуты, когда следующая не по средствам (D-10); гость с киоска — `403 postpaidNotAllowed`. С кассы — участник и гость (`limits.guestPostpaid`, по умолчанию включено), без лимита, если `limits.memberDebtLimit`/`guestDebtLimit` не заданы; лимит сеанса запоминается при открытии (`sessions.debt_limit`) |
| Блокировка | — | не останавливает оплату (`SessionState.cs:23` агента устарел) |
| `/sessions/current` | `pcId` не сверяется | `403 pcMismatch` |
| Неверный пароль | считается на каждый запрос (агент повторяет после refresh → −2), по имени | по имени, известному или нет; один повтор `X-Trace-Id` бесплатный; 5 за 15 мин — `attemptsLeft=0`; попытки по одному имени по очереди |
| `offlineHash` | строка вида Argon2, агент её не проверит | PBKDF2 в формате агента, заново из присланного пароля |
| Лояльность | очки на киоске отдельно от уровней кассы | уровни клуба по `lifetime_spent`; `points = spent / 100` |
| `lifetime_spent` | возвраты не учитываются | `− refund` |
| Тариф удалён | удаляется совсем | soft delete, цена постоплаты заморожена в сеансе |
| Журнал кассира | пишется до проверок, 5000 записей | после проверок, в транзакции действия, append-only без лимита |
| X/Z-отчёт смены | транзакции по времени, наличные — регуляркой по описанию | строки леджера по `shift_id`, наличные — `method = cash` |
| Неверный PIN | без ограничений | в базе (D-76): 5 с одного источника (IP, IPv6 — /64, или браузер, которому клуб доверяет) за 15 мин; 30 за сутки со всех новых браузеров клуба и 30 — со всех доверенных → `429 {retryAfterSec, scope}` |
| Номер места | повторы разрешены | занятый номер — `400 number taken` |
| Завершение с кассы | `sessionUpdated` агенту | команда `endSession {reason: admin}`, без push (§5.7) |
| `pcStatusChanged` | рассылается | не шлётся (AsyncAPI notImplemented), касса опрашивает |

## Контракт

`contracts/` — копия бандла `club-contracts` на коммите из `contracts/REF`. Обновление:

```powershell
./server/scripts/sync-contracts.ps1                 # ../club-contracts на HEAD
./server/scripts/sync-contracts.ps1 -Ref <commit>
```

Скрипт берёт файлы из git-объектов коммита, пишет `REF` и пересобирает `openapi.json` и `asyncapi.json` (нужны git и
python с PyYAML). CI проверяет, что оба json собраны из своих yaml и что оба yaml совпадают с `club-contracts@REF`. Если
коммит `REF` ещё не запушен в `deepunites/club-contracts`, сравнение пропускается с предупреждением.

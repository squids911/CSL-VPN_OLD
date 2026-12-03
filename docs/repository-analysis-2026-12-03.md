# Анализ репозитория CSL-VPN и веток

Дата анализа: 2026-12-03. Объект: `squids911/CSL-VPN`, ветка `main` на коммите `328ebfa` («Fix netsh gateway argument overload»), состояние `origin` на момент анализа. Рабочая ветка сессии `arena/7dec3db4-csl-vpn` идентична `main` (рабочее дерево чистое).

---

## 1. Краткое резюме

| Показатель | Значение |
|---|---|
| Всего коммитов в `main` | 127 |
| Всего коммитов во всех ветках | 522 |
| Удалённых ветвей (без `main`) | 35: **14 влиты**, **21 не влита** |
| Тегов | `v0.1.0`, `v0.1.1`, `v1.0.1`, `v1.0.2` (последний — `latest`) |
| Файлов в `main` | 89 |
| C# кода | 5 704 строки |
| Тестов | 55 `[Fact]/[Theory]`, 4 тест-проекта |
| Проектов .NET | 8 (4 prod + 4 test) |
| PR (всего) | 29: 23 merged, 6 closed без merge |
| Issues | нет ни одного |
| Версия в `Directory.Build.props` | 1.0.2 |
| Версия в README / docs / `Build-Bundle.ps1` / `.iss` | 1.0.0 / 1.0.0 / 1.0.1 / 1.0.1 — расхождение |

**Итог.** Продукт технически зрелый для своего масштаба: чистая слоистая архитектура (Control Plane + Shared + Windows Service + Tray), хорошие практики безопасности (PBKDF2, SHA-256-хэши секретов, constant-time сравнение, CSRF, fail-closed для RADIUS, антиспуфинг через ipset), реальные интеграционные тесты на PostgreSQL, воспроизводимая упаковка с проверкой SHA-256 и Authenticode для сторонней нагрузки. Главные проблемы — **в процессе и в эксплуатационных деталях**: 21 из 35 ветвей «висит» без пользы (из них 13 — rebase-дубли уже влитого), `main` пушится напрямую в обход PR, а часть правок вообще не имеет коммита-источника; CI был красным на двух промежуточных коммитах trunk; версии в артефактах рассинхронизированы (1.0.2 / 1.0.0 / 1.0.1). Функциональных блокеров два: **туннель выключен по умолчанию**, хотя документация утверждает обратное, и **SoftEther-реконсайлер роняет весь API** вместо fail-closed при ошибке конфигурации.

---

## 2. Что это за проект

Централизованно управляемый L2/Ethernet VPN для Windows-клиентов:

- **Control Plane** — ASP.NET Core (.NET 10) + PostgreSQL 17, разворачивается в Docker Compose на Ubuntu 26.04 за Nginx Proxy Manager.
- **Data Plane** — SoftEther VPN Server (hub `CSL`, TCP 5555), клиенты — Windows с bundled SoftEther VPN Client 4.44 Build 9807.
- **Windows-клиент** — LocalSystem-служба (`CSL.Vpn.WindowsService`) + трей (`CSL.Vpn.WindowsTray`) + Inno Setup-инсталлятор.
- **Администрирование** — серверный UI `/admin/ui` (cookie-сессии на HMAC, CSRF, тёмная тема) + REST `/admin` с `X-Admin-Key`.

### Поток регистрации устройства

1. Администратор задаёт общий «network password» в `/admin/ui` (хранится как PBKDF2-SHA256, 600 000 итераций).
2. Трей запрашивает пароль и передаёт его службе через именованный канал `CSL.Vpn.NetworkEnrollment` (ACL: SYSTEM + Authenticated Users, deny Network).
3. Служба вызывает `POST /enroll`: проверка PBKDF2 → транзакция (создание/реактивация устройства, резервирование адреса из `10.255.0.0/22` через `FOR UPDATE SKIP LOCKED`, ротация per-device credential, закрытие старых сессий).
4. Далее — heartbeat раз в 60 с, один активный сеанс на устройство (partial unique index + `ON CONFLICT`).
5. SoftEther-аутентификация делегируется встроенному RADIUS-фасаду (UDP 1812, только loopback): `User-Name` = GUID устройства, `User-Password` = его credential.
6. `SoftEtherIpBindingService` каждые 15 с сверяет ACL в SoftEther (`CSL-IP-BINDING:v1:`), после чего ставит `vpn_policy_synced_at`; RADIUS **fail-closed**, пока флаг не выставлен.
7. `CleanupService` раз в час отзывает устройства, неактивные 14 дней (`revocation_reason='inactive'` — допускает повторную регистрацию; `'admin'` — блокирует навсегда).

### Структура репозитория

```
src/CSL.Vpn.ControlPlane   — API, RADIUS, SoftEther ACL-реконсайлер, admin UI, мигратор
src/CSL.Vpn.Shared         — DTO-контракты, DeviceIdentifier
src/CSL.Vpn.WindowsService — агент (Worker, ControlPlaneClient, ClientIdentityStore, SoftEtherTunnelManager, ClientUpdateService)
src/CSL.Vpn.WindowsTray    — WinForms-трей
db/migrations              — 6 SQL-миграций (embed-ресурсы + init-скрипты для compose)
deploy/                    — compose, .env.example, updater (systemd .service/.timer/.path), sync-antispoof.sh
packaging/                 — Build-Bundle.ps1, CSL-VPN.iss, Install/Uninstall ps1, third-party notices
docs/                      — 9 документов (API, архитектура, деплой, cutover, обновления, клиент, установщик)
tests/                     — 4 проекта (Unit ×3 + Integration на реальном PostgreSQL)
.github/workflows          — ci.yml, release-installer.yml
```

---

## 3. Анализ веток

### 3.1 Влитые в `main` (14) — можно удалять

`feature/device-ip-binding`, `feature/device-ip-binding-full`, `feature/enrollment-api`, `feature/ipam-gateway-fix-and-rate-limiting`, `feature/packaging-and-backups`, `feature/radius-data-plane`, `feature/security-hardening-phase1`, `feature/security-hardening-phase2`, `feature/softether-password-confirmation`, `feature/windows-client-and-tests`, `fix/ci-softether-setup`, `fix/softether-password-confirmation`, `fix/softether-radius-account-setup`, `scaffold/initial`.

Все они являются предками `main`; их diffs к `main` — целиком «откаты» (удаления), т.е. ничего полезного не теряется.

### 3.2 Не влиты, но фактически уже в `main` (13) — дубликаты, подлежат удалению

Проверено через `git cherry` / `git diff`: уникальных, отсутствующих в `main` изменений **нет**, отличие — только потому, что изменения попали в trunk squash-ом/переписанным коммитом.

| Ветка | Коммитов «не в main» | Реальная уникальность |
|---|---|---|
| `feature/admin-ui` | 2 | **регресс**: в `main` уже есть fail-closed (7313b19/7a0f976/34b0c92), а ветка — состояние до него (см. §5.2) |
| `feature/installer-launch-checkbox` | 2 | в `main` (0717b00/186239d) |
| `feature/softether-radius-account-setup` | 2 | в `main`, плюс мёртвый код `enrollment_codes` |
| `fix/shared-password-installer-safety` | 12 | в `main` (e86c072) |
| `fix/safe-api-rollback` | 2 | в `main` (472e415) |
| `fix/softether-zlib-resource-extraction` | 76 | в `main` (плюс лишний `release.yml`) |
| `feature/softether-zlib-resource-fix` | 102 | в `main` |
| `fix/stop-tray-before-reinstall`, `fix/windows-client-reconnect-and-revocation`, `feature/weekly-github-updates-dark-ui`, `integration/admin-ui-main`, `release/1.0.1-version-bump`, `release/v1.0.2-version` | 79–124 | в `main` (релизные метки уже в теге `v1.0.2`) |

Особые случаи:
- `fix/windows-client-reconnect-and-revocation` влита в `main` как `Merge: ...` (a5d8ef9), но tip ветки переписан → `--is-ancestor` = false, при этом контент совпадает.
- `feature/admin-dashboard-installer-diagnostics` и `feature/device-management-ui` имеют **идентичное дерево** (побайтово): обе — снимок `main` до #27/#28. Это одинаково мёртвые ветки.
- `v1.0.2` (тег) указывает на `57ef044`; `main` ушёл на 86 коммитов вперёд, дерево совпадает с тегом только в `Directory.Build.props` (`main` не менял версию после релиза, хотя после тега изменились RADIUS-код, туннель, admin UI и doc-и — см. §5.6).

### 3.3 Не влиты и содержат УНИКАЛЬНЫЕ изменения (4) — требуют решения

| Ветка | Что уникального | Оценка |
|---|---|---|
| `develop`, `docs-and-client-integration`, `feature/windows-installer`, `feature/windows-installer-softether` | Параллельная, более ранняя архитектура `client/` (`CSLVpn.Client.Core`, `CSLVpn.Service`, `installer/`), старый workflow `build.yml`, файл `Qwen_powershell_20261117_60ryvm5aa.txt` | **Мусор/мёртвая ветка разработки** от 2026-11-06…17. Покрыто новой архитектурой `src/*`. Архивно или удалить. |
| `feature/softether-radius-account-setup` | Уникален только `enrollment_codes` endpoint (`POST /admin/enrollment-codes`) в `AdminEndpoints.cs` + комментарий | **Мёртвый код**: таблица `enrollment_codes` есть в `0001_initial.sql`, но полностью не используется в `main`. Удалить. |
| `fix/softether-password-argument` (1 коммит `943dd5b`) | Возврат пароля SoftEther **в аргументы командной строки** (`/PASSWORD:...`) вместо stdin | **Опасно** (утечка секрета в список процессов) и уже отвергнуто в `main`. Удалить. |
| `fix/ip-binding-readiness-fail-closed` (5 коммитов `5f31d90`) | fail-closed на ре-enroll + плюс **регресс netsh** (3-аргументная перегрузка `BuildNetshArguments`, которой больше нет) | Не вливать как есть: конфликт/несовместимость с `328ebfa`. Логику fail-closed в `main` уже реализовали напрямую (7313b19/7a0f976/34b0c92). Закрыть PR #29 (уже закрыт) и удалить ветку. |

### 3.4 Ветки «в работе», меняющие смысл продукта

- `feature/admin-ui` = `main` минус fail-closed. Опасна как источник случайного реверта. Удалить.
- PR #29 создавался в `feature/admin-ui`, а не в `main` — отсюда закрытие «изменения уже применены к main».

---

## 4. Анализ кода: сильные стороны

1. **Безопасность секретов.** Credential — 32 байта CSPRNG, в БД только SHA-256; cookie админки — HMAC-SHA256(AdminApiKey) с expiry внутри значения, CSRF — HMAC от cookie (stateless, без БД); сравнения через `CryptographicOperations.FixedTimeEquals`.
2. **Fail-closed архитектура RADIUS/IP-binding.** RADIUS не пускает устройство, пока `vpn_policy_synced_at IS NULL`; реконсайлер сначала снимает флаги, затем читает ACL обратно из SoftEther и сверяет точное соответствие (приоритеты 1 и 2 зарезервированы, при конфликте с ручными правилами — исключение). Правильное решение, редко встречающееся в подобных проектах.
3. **Транзакционность жизненного цикла.** `FOR UPDATE` на `devices` синхронизирует heartbeat/revoke/enroll; `ON CONFLICT (device_id) WHERE ended_at IS NULL` превращает реконнект в heartbeat; lease-ы адресов — `FOR UPDATE SKIP LOCKED`.
4. **Rate limiting с корректной обработкой X-Forwarded-For** (только от доверенного прокси, правый хост) — `ClientIpPartitionKey`.
5. **Мигратор** с advisory-lock, baseline для «пре-миграторных» БД, удалением внешних `BEGIN/COMMIT` и одной транзакцией на миграцию — аккуратно.
6. **Обновления.** Серверный updater: скачивание tarball по тегу, бэкап PostgreSQL, пересборка только `api`, откат только образа (никогда не трогает БД — проверяется grep-тестом в CI), systemd `.timer/.path`. Клиентский updater: сверка SHA-256 из `SHA256SUMS.txt`, silent install.
7. **Упаковка.** Пиннинг SoftEther 4.44 Build 9807 по размеру + SHA-256 + проверке Authenticode, распаковка length-prefixed zlib из `DATAFILE`, проверка «≥50 МБ» и контрольной суммы в CI и в release-workflow.
8. **Тесты осмысленные**, а не декоративные: concurrency (`Concurrent_heartbeat_and_revocation_never_leave_an_active_session`), идемпотентность миграций, парсинг RADIUS, ACL-политика, ACL-защита identity.json, rate limiting, cookie-политика за прокси.

---

## 5. Найденные проблемы (по приоритету)

### P0 — блокеры выпуска / корректность продукта

**5.1 Туннель по умолчанию выключен, документация утверждает обратное.**
`src/CSL.Vpn.WindowsService/appsettings.json:9` → `"Enabled": false`; `packaging/Install-CslVpn.ps1:147` лишь печатает «Tunnel.Enabled preserved», не включая его; при этом `docs/windows-client.md:24` — «The installer enables the SoftEther tunnel». Итог: после установки v1.0.2 устройство регистрируется, heartbeat идёт, а VPN-подключения нет. Нужно либо ставить `true` в упаковке/инсталляторе, либо явно описать ручное включение и добавить пункт в чек-лист `docs/roadmap.md`.

**5.2 SoftEther-реконсайлер валит HostedService при неверной конфигурации (fail-closed не срабатывает).**
Ветка `fix/ip-binding-readiness-fail-closed` (и `main` до неё, 9101260) сначала **валидирует** конфигурацию, и только потом обнуляет `vpn_policy_synced_at`; `SoftEtherIpBindingService.cs:45–53` бросает `InvalidOperationException` из `ExecuteAsync` при некорректных `SoftEther:ApiUrl/HubName/AdminPassword`. В .NET 8+ необработанное исключение в `BackgroundService` останавливает хост → **падает весь API** (`/enroll`, `/session/*`, `/admin/ui`), при этом старые флаги готовности **не сняты**, т.е. RADIUS-политика остаётся в неопределённом состоянии. В `main` порядок исправлен (`34b0c92 Reset IP policy readiness before SoftEther config validation`: reset до валидации), но `throw` остался — падение процесса не устранено. Ожидаемое поведение: залогировать и остаться в fail-closed (`return`), а не ронять сервис. Заодно статус в `main` (`328ebfa`) стоит зафиксировать регрессионным тестом.

### P1 — процесс и история

**5.3 Прямые пуши в `main` в обход PR + history rewrite (частичный, документированный).**
20 последних коммитов `main` (включая фиксы безопасности `7a0f976`, `34b0c92`) — прямые push без PR. Часть дублей объясняется **rebase** (одинаковые patch-id, разные SHA: `0acaf25`↔`186239d`, `72d5b7f`↔`0b3bbbb`↔`fe69321`, `cf63f1f`↔`f4ead9a`, `57ef044`↔`6cb2973`), но в `main` есть и **содержательные изменения без какого-либо коммита-источника** — например, `DefaultDirName={autopf}\CSL VPN` в `packaging/CSL-VPN.iss` (в `fb3e986` там `\\`), т.е. правка сделана «мимо» git-истории. CI-триггер `push: branches: [main, develop, feature/*, fix/*, integration/admin-ui-main]` — рабочая ветка `arena/*` **не покрыта**, а `pull_request` покрывает только `main/develop/integration/admin-ui-main`. Включить branch protection (PR + зелёный CI) и добавить `arena/*` в триггеры.

**5.4 Переписанная история, ломающая аудит и blame.**
`main` в клоне «grafted» (граница на `328ebfa`), `git rev-list origin/main` = 127, `--all` = 522; после `--unshallow` видно, что `main` содержит коммиты с теми же сообщениями, что и ветки, но с другими SHA, а merge-коммит #27 ведёт на `c241776`, а не на tip ветки `813d277`. Последствия: `git cherry` даёт ложные «уникальные» коммиты, `--is-ancestor` не работает, невозможно понять, что уже выпущено. Рекомендация: прекратить переписывать trunk; впредь — merge/squash через PR, и один раз задокументировать текущую базу.

**5.6 Версия рассинхронизирована между артефактами.**
`Directory.Build.props` = 1.0.2; `README.md:7,33,36,38` = 1.0.0; `docs/windows-installer.md:35,39` = 1.0.0; `packaging/Build-Bundle.ps1:2`, `packaging/CSL-VPN.iss:2,5` = 1.0.1. CI собирает инсталлятор с версией `-ci` от `Directory.Build.props`, а release-workflow — от тега, поэтому расхождение пока не проявляется, но документация уже врёт. Ввести single-source (например, генерировать `Version` из тега и подставлять в README/доки, или хотя бы выровнять все упоминания на 1.0.2).

**5.7 21 «мёртвая» ветка + закрытые PR создают шум.**
Удалить влитые и дубликаты (§3.1–3.2), закрыть/удалить уникальные-мёртвые (§3.3). Это уберёт риск случайного `git merge` регресса (`feature/admin-ui`) и повторного внедрения пароля в argv (`fix/softether-password-argument`).

### P2 — надёжность / наблюдаемость / эксплуатация

**5.8 Молчаливый `EnrollmentEndpoints` при `return` внутри транзакции.**
`EnrollmentEndpoints.cs` возвращает `Error("device_revoked")` / `pool_exhausted` изнутри `await using var transaction` — транзакция откатывается при dispose (корректно), но `catch (PostgresException ... UniqueViolation)` ловит **любую** unique-ошибку, не только `devices_display_name_lower_uq`, и маппит её в `display_name_in_use`. При росте схемы (`device_credentials.secret_hash UNIQUE`) это может дать ложную диагностику. Лучше проверять `exception.ConstraintName`.

**5.9 Admin UI: заявленное логирование отсутствует.**
`AdminUiEndpoints.cs:515` — «Access is logged and rate-limited», но ни один обработчик UI ничего не логирует (нет `ILogger` вообще). либо добавить логирование входов/отказов/ревокаций (без секретов), либо убрать текст.

**5.10 `POST /enroll` не защищён от подмены `deviceId` (by design, но стоит зафиксировать).**
Клиент сам присылает GUID; при утечке общего пароля атакующий может «занять» чужой/произвольный GUID (включая GUID существующего устройства — но только если оно не активно: реактивация `inactive` разрешена; для активного устройства `display_name_in_use`/перепривязка адреса). Смягчающие факторы: rate limit 30/мин на IP, PBKDF2 600k, уникальность имени. Задокументировать модель угроз в `docs/architecture.md` и рассмотреть привязку к имени машины + TTL резервации.

**5.11 Клиентский auto-update без проверки подписи.**
`ClientUpdateService.cs:219` запускает скачанный exe после проверки только SHA-256 из того же релиза. Это защищает от порчи трафика, но не от компрометации GitHub-аккаунта/релиза. Инсталлятор не подписан (это уже отмечено в README). До появления code-signing сертификата — добавить проверку `Get-AuthenticodeSignature` для подписанных сборок и/или pinned public key в клиенте.

**5.12 Эксплуатационные дефолты `deploy/`.**
`deploy/compose.yaml` монтирует в `docker-entrypoint-initdb.d` только `0001` и `0002` (остальное применяет мигратор — ок), но `sync-antispoof.sh` и `update-server.sh` жёстко зашивают `deploy-db-1`, `cslvpn`/`cslvpn`, `/opt/csl-vpn`, `10.254.100.252` — при переименовании проекта compose или смене сети всё тихо ломается. Стоит читать из `deploy/.env` (`POSTGRES_DB/USER`, `DB_CONTAINER`) или вычислять через `docker compose ps -q db`. `sync-antispoof.sh` к тому же не входит в `deploy/install-updater.sh` — ставится вручную (в комментарии сказано «Installed by hand»), что легко забыть на новом сервере.

**5.13 `install-updater.sh` фиксирует `image: deploy-api:pr13-updates`.**
Жёстко зашитый тег образа после установки апдейтера (артефакт одной итерации). Заменить на `deploy-api:install` или тег релиза.

**5.14 Отсутствуют базовые репозиторные артефакты.**
Нет `LICENSE` (при наличии `THIRD-PARTY-*`), `SECURITY.md` (для проекта с моделью угроз это важно), `.editorconfig`, solution-файла (`dotnet test` идёт по путям — работает, но IDE-опыт и `dotnet build` всего решения неудобны), `CODEOWNERS`/Dependabot. CI использует `actions/checkout@v4`, `setup-dotnet@v4`, `upload-artifact@v4` — GitHub уже выдаёт предупреждение о deprecated Node 20 (см. аннотации последнего зелёного run).

### P3 — стиль/мелочи

- `AdminUiEndpoints.cs` — 527 строк с инлайн-CSS/JS/HTML в строках: тяжело поддерживать; вынести в Razor/static-файлы (или хотя бы шаблоны) при следующей правке UI.
- `SoftEtherIpBindingService.cs` — 361 строка с HTTP-обвязкой SoftEther в том же файле, что и бизнес-логика; разделить клиент/реконсайлер.
- `NpgsqlDataSource.Create(...)` в тестах создаётся вручную рядом с фикстурой (например, `SecurityAndPoolTests`) — можно переиспользовать фикстуру.
- Тексты ошибок/логов — только на английском, UI — тоже; при работе с CSL (Беларусь) может понадобиться локализация, но это осознанный выбор.
- `Directory.Build.props` задаёт `TreatWarningsAsErrors` — хорошо; при этом нет `AnalysisLevel`, `EnforceCodeStyleInBuild`.
- `Worker.cs`: `Task.Delay(..., stoppingToken)` в catch без `try` — при остановке службы возможен `OperationCanceledException`, который выйдет из `ExecuteAsync` (штатно, но шумно в логах).

---

## 6. Состояние CI и релизов

Последние прогоны (`gh run list`):

| Run | Ветка | Итог |
|---|---|---|
| 46994765233 | `main` …`328ebfa` | **success** (dotnet, installer, integration) |
| 46993927072 | `main` …`186239d` | failure: «Test Windows client», «Build complete Windows installer» |
| 46993110388 | `fix/ip-binding-readiness-fail-closed` | failure: те же два джоба |
| 46992223487 | `main` (merge #27) | failure: те же два джоба |

То есть **два подряд промежуточных коммита в `main` были красными**, а финальный `328ebfa` — зелёный. Причина красного — тест `SoftEtherTunnelManagerTests`, вызывающий `BuildNetshArguments` с 4 аргументами, тогда как в `main` (после `34b0c92`) сигнатура была 3-аргументной; `328ebfa` вернул 4-аргументную перегрузку — компиляция снова сходится. Это подтверждает, что ветку `feature/admin-ui`/`fix/ip-binding-readiness-fail-closed` собирали поверх устаревшей базы и проверяли не тот код, который попадал в trunk.

Релизы: `v1.0.2` (latest, с `CSL-VPN-Setup-1.0.2.exe` + `SHA256SUMS.txt`), `v1.0.1` (собран ботом), `v0.1.0`, `v0.1.1`. Issues на GitHub нет (что при таком объёме «мёртвых» веток говорит: работа велась вне трекера).

---

## 7. Что уже хорошо закрыто (по `docs/architecture.md` / `docs/roadmap.md`)

- Автоматическая регистрация без «очереди одобрения», PBKDF2-верификатор.
- Индивидуальные credentials, ревокация, 14-дневная экспирация, очистка адресов.
- Fail-closed IP-binding + ARP-фильтрация в hub (`ApplyIPv4AccessListOnArpPacket`).
- Антиспуфинг на tap (`ipset cslvpn-active`, drop IPv6).
- Серверный и клиентский автообновления с бэкапом/откатом.
- Неподписанный инсталлятор, отсутствие живой валидации L2 — честно задокументированы как незакрытые.

Пробелы, которые **не** закрыты и подтверждены кодом/доками: ARP-spoofing между клиентами внутри пула (нет MAC↔IP binding), overlapping-подсети площадок, hairpin NAT к `https://v.csl.by` изнутри туннеля, MTU/адаптер-лайфсайкл на реальном железе, code signing.

---

## 8. Рекомендации по шагам

**Сразу (до следующего релиза):**
1. Включить туннель по умолчанию или исправить `docs/windows-client.md` (§5.1).
2. Не давать `SoftEtherIpBindingService` ронять хост; логировать и оставаться fail-closed (§5.2).
3. Зафиксировать регрессионным тестом порядок «reset → валидация → reconciler» (§5.2).
4. Выровнять версии на 1.0.2 в README/docks/ps1/iss (§5.6).

**Гигиена репозитория:**
5. Удалить 14 влитых и 13 дублирующих ветвей; удалить `develop`, `docs-and-client-integration`, `feature/windows-installer*`, `fix/softether-password-argument`, `feature/softether-radius-account-setup`, обе `feature/*-installer-diagnostics|device-management-ui` (§3).
6. Удалить мёртвую таблицу `enrollment_codes` отдельной миграцией `0007_drop_enrollment_codes.sql` (или реализовать фичу осознанно) (§3.3).
7. Включить branch protection для `main` (PR + required checks), добавить `arena/*` в CI-триггеры, поднять v5/v6 actions (§5.3–5.4).
8. Добавить `LICENSE`, `SECURITY.md`, `.editorconfig`, solution-файл, Dependabot (§5.14).

**Надёжность:**
9. Уточнить маппинг `UniqueViolation` по имени constraint (§5.8); добавить логирование в admin UI (§5.9); параметризовать дефолты `deploy/*.sh` из `.env` и включить `sync-antispoof.sh` в install-updater (§5.12–5.13); добавить Authenticode-проверку в клиентский апдейтер (§5.11).

**Продукт:**
10. Закрыть перечисленные в `docs/roadmap.md` пункты живой валидации: чистая VM Win10/11, upgrade/uninstall, LocalSystem до логина, реальный SoftEther, отсутствие default gateway, reconnect/reboot, два клиента L2, MTU, hairpin NAT. Подписать инсталлятор.

---

## 9. Приложение: артефакты анализа

- `git rev-list --count origin/main` = 127; `--all` = 522; ветвей 35 (+`main`), из них 14 merged / 21 unmerged.
- Список «уникально-мёртвых» ветвей и их коммитов — §3.2–3.3.
- Дерево `feature/admin-dashboard-installer-diagnostics` побайтово равно `feature/device-management-ui`.
- Rebase-дубли подтверждены `git patch-id --stable`: `0acaf25`≡`186239d`, `72d5b7f`≡`0b3bbbb`≡`fe69321`, `cf63f1f`≡`f4ead9a`, `57ef044`≡`6cb2973`; при этом `main` содержит и правки без коммита-источника (напр. `DefaultDirName` в `.iss`).
- `main` в клоне приходит «shallow/grafted» и требует `git fetch --unshallow` перед любым анализом истории.
- `git cherry origin/main <branch>` по 13 «дубликатам» даёт 0 эквивалентных коммитов только из-за разных SHA (результат переписывания истории).
- Зелёный прогон CI `46994765233` имеет 3 аннотации о deprecation Node 20 для `checkout@v4`, `setup-dotnet@v4`, `upload-artifact@v4`.

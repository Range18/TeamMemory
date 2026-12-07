# Матрица соответствия требованиям регламента

Дата сверки: 7 декабря 2026 года. База: `main@445aa7b`, релизы `v0.4.0` и `v0.4.1`.

Разделы логирования и трассировки дополнены реализацией #10 на базе `main@f6c01ab`; отдельный локальный прогон обозначен E10. Остальные исторические результаты не перенесены на новую ревизию.

CRUD, Users, безопасные ошибки и HTTP suite дополнены реализацией #11 на базе `main@8554f41`; локальный прогон E11 не означает новый production rollout.

Unit-покрытие бизнес-логики добавлено реализацией #13 на ветке `ci-check`
(коммит `f2a05fb`); локальный прогон 2026-12-07 дал 41 тест и 98.85% line
coverage, CI run ещё не подтверждён отдельной ссылкой.

Документ сопоставляет требования регламента с текущим кодом и конфигурацией, способом проверки и фактическим доказательством либо открытой задачей. Он не заменяет отчёт о новом прогоне: реализации и проверки разделены, старые результаты не переносятся на новый commit. Перечень требований приведён по тексту регламента, переданному для задачи #25; статусы и открытые задачи сверены с issue #8–#24. Матрица не утверждает полное соответствие регламенту.

## Как читать матрицу

**Реализация**

- `Реализовано` — требование закрыто кодом или конфигурацией.
- `Частично` — есть рабочая основа, но перечисленные ограничения не закрывают требование полностью.
- `План` — не реализовано, есть открытая задача.
- `Опционально` — требование помечено в регламенте как необязательное.

**Проверка**

- `Проверено` — есть фактический прогон с датой, commit SHA, командой и ссылкой.
- `Частично` — проверена только часть требования либо проверка была на другой ревизии.
- `Не проверено` — фактического прогона нет.
- `Нет доступа` — проверка требует внешней инфраструктуры или настроек, которых нет в этой среде.

## Обозначения доказательств

- **E1** — [CI run 47696590829](https://github.com/Range18/TeamMemory/actions/runs/47696590829), 2026-12-06, commit `aa1dcc1`, success. Jobs: `backend` (`dotnet build`, `--analysis-only`, полный прогон с PostgreSQL, `--rabbit-only`), `frontend` (`npm ci`, `npm run build`), `docker` (четыре образа), `ci-ok`.
- **E2** — [PR CI run 47696373224](https://github.com/Range18/TeamMemory/actions/runs/47696373224), 2026-12-06, commit `1345bfe`, success. Подтверждает запуск CI на pull request, но не фактическое состояние branch protection.
- **E3** — [Release run 47632522000](https://github.com/Range18/TeamMemory/actions/runs/47632522000), 2026-12-06, commit `2ee4198` (v0.3.0), success. Исторический прогон: собирает и публикует четыре образа в GHCR, затем обновляет VM через SSH и Docker Compose. Этот способ деплоя удалён в #24.
- **E4** — [metrics-validation.md](metrics-validation.md), 2026-12-07, база `10b3659`: метрики HTTP/DB/Worker и живая связка сервисов в отдельном тестовом окружении. Не является прогоном на `aa1dcc1`.
- **E5** — [deploy/k8s/README.md](../deploy/k8s/README.md) и [metrics-validation.md](metrics-validation.md): старые манифесты и minikube-сценарий; живой rollout в minikube не выполнялся. В `kuber-deploy` minikube удалён, добавлены k3s-overlays, release gate, smoke и rollback, но новый Release run ещё не выполнялся.
- **E6** — [docs/telemetry.md](telemetry.md) и код `Shared.Observability`: конфигурация OpenTelemetry/Jaeger; скриншотов и замеров трасс в репозитории нет.
- **E7** — [CI run 47711268324](https://github.com/Range18/TeamMemory/actions/runs/47711268324), 2026-12-07, commit `2123d02`, success. Jobs: `quality` (`dotnet format --verify-no-changes`), `backend` (сборка с анализаторами, `--analysis-only`, PostgreSQL, `--rabbit-only`), `frontend` (`npm ci`, `npm run lint`, `npm run build`), `docker` (четыре образа), `ci-ok`.
- **E8** — [Release run 47715392030](https://github.com/Range18/TeamMemory/actions/runs/47715392030), `v0.4.0`, commit `c1a7125`, success. `verify-ci` подтвердил CI-зелёный SHA и `ci-ok`; `build` запушил четыре digest-образа; `deploy-k8s-test` прошёл k3d smoke и rollback-check; `deploy-k8s-production` пропущен, потому что `K8S_PRODUCTION_ENABLED` не был включён; branch protection — `UNVERIFIED`.
- **E9** — [Release run 47716706350](https://github.com/Range18/TeamMemory/actions/runs/47716706350), `v0.4.1`, commit `445aa7b`, success. Тот же gate/build/k3d smoke. Production вручную развёрнут в k3s на Yandex Cloud VM из digest-образов `v0.4.1`; проверены `/health` (200), `/` (200), `/api/auth/me` без initData (401), webhook без secret (401), consumers `TelegramMessageCreated` и `GroupRegistration`. Self-hosted runner и branch protection не подтверждены.

- **E10** — [telemetry-validation.md](telemetry-validation.md), 2026-12-07, ветка `feat/serilog-elk-signalr-tracing` от `f6c01ab`: сборка, PostgreSQL/RabbitMQ checks, реальные ELK/Jaeger с синтетическим webhook и mock LLM. Подтверждена серверная отправка SignalR, браузерный receive-span не реализован.

## Стек и инфраструктура

**E11** — [tasks-api-validation.md](tasks-api-validation.md), 2026-12-07, ветка `feat/tasks-users-http-api` от `8554f41`: настоящие HTTP pipelines трёх сервисов, Users/backfill/FK, CRUD/конкурентные версии, полный PostgreSQL/RabbitMQ checks и контейнерный smoke через nginx с доставкой REST-события в Dashboard. UI и реальные Telegram/LLM не использовались.

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| STK-01 | C#, ASP.NET Core | Реализовано | Проверено | `TeamMemory.sln`, `src/*/*.csproj`, `net10.0` | E1 |
| STK-02 | Микросервисы, минимум 3 | Реализовано | Проверено | `src/IngestionService`, `src/AnalyticsService`, `src/DashboardService`, `frontend` | E1 |
| STK-03 | Docker + Kubernetes | Реализовано | Проверено | Dockerfile ×4, `deploy/k8s/overlays/*`, `deploy/k8s/release.py` | Docker — E1; K8s render/schema tests — CI; live k3s rollout — E9 |
| STK-04 | Деплой в minikube (локально); Yandex Cloud — опционально | Реализовано | Проверено | `deploy/k8s/overlays/production`, `docs/yandex-cloud-demo.md`, `.github/workflows/release.yml` | Production — k3s в Yandex Cloud; minikube удалён; live rollout — E9 |
| STK-05 | RabbitMQ + MassTransit | Реализовано | Частично | `MessagingServiceCollectionExtensions.cs`, `Program.cs`, MassTransit 8.5.12 | E1 (`--rabbit-only` — raw RabbitMQ.Client); реальные publishers/consumers — #22 |
| STK-06 | Конфигурация через env, секреты вне репозитория | Реализовано | Частично | DotNetEnv, `.env.example`, `deploy/k8s/secret.env.example`, `.gitignore`, K8s Secrets | Код/конфиг; внешние секреты и история Git не проверялись |
| STK-07 | Serilog → stdout (JSON) → ELK | Реализовано | Проверено | `LoggingExtensions.cs`, `docker-compose.logging.yml`, `deploy/logging/` | E10; опциональный локальный Compose-стек |
| STK-08 | Prometheus `/metrics` | Реализовано | Проверено | `Shared.Observability`, `deploy/k8s/base/prometheus.yml`, `/metrics` | E4; metrics-проверки входят в E1 |
| STK-09 | OpenTelemetry → Jaeger | Реализовано | Частично | `Shared.Observability`, Jaeger в Compose/K8s | E1 (`TraceContextChecks`), E6; live-артефакта трассы нет; #7 закрыт |
| STK-10 | CI/CD GitHub Actions или GitLab CI | Реализовано | Проверено | `.github/workflows/ci.yml`, `.github/workflows/release.yml`, `deploy/scripts/release_gate.py` | E1, E2, E7, E8, E9; branch protection — `UNVERIFIED` |

## Сервисы

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| SVC-01 | WebAPI (REST): CRUD, публикация событий в RabbitMQ, аутентификация | Реализовано | Проверено | `AnalyticsService/Api/TasksApi.cs`, `Shared.Web`, `OutboxPublisher.cs` | E11; единственный владелец задач — Analytics, права проверяет Dashboard |
| SVC-02 | Worker: фоновая обработка очереди, периодические задачи, idempotency, lease | Частично | Частично | `Processing/AnalysisWorker.cs`, `OutboxPublisher.cs`, `BacklogMetricsWorker.cs`, `DigestNotificationWorker.cs`, `DatabaseSessionLock.cs` | Идемпотентность и advisory locks проверены E1; lease/TTL/fencing отсутствует — #16 |
| SVC-03 | SignalR: real-time уведомления | Реализовано | Частично | `Hubs/GroupsHub.cs`, `DigestNotificationWorker.cs`, `GroupRegistrar.cs`, `frontend` | Smoke-сценарий в E5 включает настоящий negotiate; фактического прогона в этой среде нет; trace context — #23 |

## Общие требования к сервисам

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| COM-01 | Контейнеризация: Dockerfile + K8s-манифесты | Реализовано | Частично | Dockerfile ×4, `deploy/k8s/base`, `deploy/k8s/overlays/*` | Docker — E1; K8s render/schema tests в CI; live k3s rollout ждёт первого Release run |
| COM-02 | HTTP на `0.0.0.0:80`, health/readiness | Реализовано | Проверено в Docker | `Shared.Observability/HealthExtensions.cs`, Dockerfile, Compose, K8s probes | [Отчёт #17](health-readiness-validation.md): non-root порт 80, DB/MQ recovery, LLM retry, CLI, SignalR и graceful shutdown; K8s render проверен, реальный rollout не выполнялся |
| COM-03 | Конфигурация из env: DB, MQ, telemetry, feature flags | Частично | Частично | `.env.example`, `appsettings*.json`, Compose/K8s env | Основные настройки из env; отдельного feature-flag механизма нет, есть флаги режимов (`LlmApi:UseJsonMode`) |
| COM-04 | Логи в stdout: Serilog, JSON, correlationId, traceId | Реализовано | Проверено | `LoggingExtensions.cs`, `CorrelationContext.cs` | E10; все три сервиса, контрольные секреты исключены |
| COM-05 | Метрики Prometheus, трассировки OpenTelemetry | Реализовано | Частично | `Shared.Observability`, `/metrics`, Jaeger | Метрики — E4; трассировки — E1 (`TraceContextChecks`), E6; live-артефакта нет |
| COM-06 | Unit- и интеграционные тесты | Реализовано | Проверено | `tests/TeamMemory.UnitTests`, `tests/AnalyticsService.Checks`, `tests/coverage` | [unit-coverage.md](unit-coverage.md): локальный прогон 2026-12-07, коммит `f2a05fb`, 41 тест, line coverage 98.85% (431/436), порог >60%; E11: настоящий HTTP pipeline, PostgreSQL и RabbitMQ |

## База данных

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| DB-01 | Любая БД | Реализовано | Проверено | PostgreSQL 17, Npgsql EF Core 10 | E1 |
| DB-02 | Минимальная схема: Users, Tasks/Jobs, Events/Logs | Реализовано | Проверено | `Dashboard.users`, `group_managers`, Analytics tasks/jobs/history/outbox, Dashboard events | E11; Users и FK/backfill, внешний Telegram ID сотрудников без cross-database FK |
| DB-03 | Индексы для частых запросов, описать в отчёте | Реализовано | Частично | `AnalyticsDbContext.cs`, `SchemaUpgrade.cs` | Назначение индексов описано в [database-schema.md](../src/AnalyticsService/database-schema.md); замеров производительности нет |
| DB-04 | Транзакции и атомарность | Реализовано | Проверено | `AnalyticsStore.cs`, `AnalyticsStore.Operations.cs`, `AnalyticsEventInbox.cs` | E1: конфликт версии, rollback, outbox, дедупликация |
| DB-05 | State management: status, attempts, lastUpdated; lease для Worker | Частично | Частично | `AnalysisBatch.cs`, `DatabaseSessionLock.cs` | `status`, `attempts`, `next_attempt_at` есть; `lastUpdated` отсутствует — #19; lease — #16 |
| DB-06 | Lease-механизм для Worker | План | Не проверено | `DatabaseSessionLock.cs` — session advisory lock | #16; текущая защита не является lease с TTL/продлением |

## Очереди RabbitMQ + MassTransit

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| MQ-01 | Топология exchange/queue в README | Частично | Не проверено | `MessagingServiceCollectionExtensions.cs`, `Program.cs`, README | README описывает в основном `TelegramMessageCreated`; полной топологии нет — #20 |
| MQ-02 | Обработка ошибок: retry, DLQ, poison-messages | Частично | Частично | MassTransit retry, error queues, `OutboxPublisher.cs` | Retry и error queues настроены; процедура восстановления poison не описана — #20; outbox poison блокирует проход — #21 |
| MQ-03 | Сценарии: события создания/обновления, асинхронные задачи, SignalR | Реализовано | Частично | `AnalyticsEvents.cs`, `TaskChangeApplier.cs`, `GroupRegistrar.cs`, `DigestNotificationWorker.cs` | RabbitMQ: `NewTaskReported`, `BlockerDetected`, `TaskAtRisk`, `TaskUpdated`, `TelegramGroupConnected`, `GroupUpdatedMessage`; SignalR: `GroupUpdated`, `DigestUpdated`; реальные MassTransit publishers/consumers — #22 |
| MQ-04 | Идемпотентность и дедупликация | Реализовано | Проверено | `InboxEvent`, `OutboxMessage`, `AnalyticsEventInbox.cs` | E1: повтор EventId, стабильный MessageId, `ON CONFLICT(event_id)` |

## Телеметрия

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| TEL-01 | Метрики: HTTP duration, success/error, queue lengths, job durations, `tasks_pending_total` | Реализовано | Проверено | `TeamMemoryMetrics.cs`, `AnalyticsMetrics.cs`, `deploy/k8s/base/prometheus.yml` | E4; `tasks_pending_total` — Gauge, не Counter |
| TEL-02 | Логи: уровни, correlationId, traceId | Реализовано | Проверено | `LoggingExtensions.cs`, `CorrelationContext.cs` | E10; env-уровни и контекст HTTP/MQ/фоновых этапов |
| TEL-03 | ELK-конфигурация в отчёте | Реализовано | Проверено | `docs/logging.md`, `deploy/logging/` | E10; stdout → Fluent Bit → Logstash → Elasticsearch/Kibana |
| TEL-04 | Трассировки: propagation через HTTP, RabbitMQ, SignalR; пример WebAPI → Worker → DB | Реализовано | Проверено | `Shared.Observability`, `DigestNotificationWorker.cs`, additive schema | E10; durable context, coalescing links, restart/retry/legacy; граница — server send |
| TEL-05 | Пример трассы WebAPI → Worker → DB | Реализовано | Проверено | `docs/telemetry-validation.md`, JSON-сводка прогона | E10; реальный Jaeger trace до SignalR; Jaeger in-memory, browser receive не утверждается |

## CI/CD

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| CI-01 | CI: сборка | Реализовано | Проверено | `.github/workflows/ci.yml` | E1 |
| CI-02 | CI: тесты | Реализовано | Проверено | `ci.yml`: `--analysis-only`, PostgreSQL, `--rabbit-only`, frontend | E1 |
| CI-03 | CI: линтеры и статический анализ | Реализовано | Проверено | `.github/workflows/ci.yml`, `Directory.Build.props`, `.editorconfig`, `frontend/eslint.config.js` | E7: `quality`, `backend`, `frontend` |
| CI-04 | Каждый PR проходит CI | Реализовано | Частично | `ci.yml`: `pull_request` | E2 подтверждает прогон на PR; фактическое состояние branch protection не проверялось — нет доступа к настройкам репозитория |
| CI-05 | CD: деплой в minikube или Yandex Cloud (build → push → apply K8s) | Реализовано | Проверено | `release.yml`, `deploy/k8s/release.py`, `deploy/k8s/overlays/*` | CI gate → GHCR → k3d smoke — E8/E9; production k3s rollout — E9 (вручную, runner не зарегистрирован) |
| CI-06 | Helm/kustomize (опционально) | Реализовано | Проверено | `deploy/k8s/base`, `deploy/k8s/overlays/*` | Render/schema tests в CI; live k3s rollout — E9 |
| CI-07 | Pipeline: build, test, lint, docker-build, push, deploy | Реализовано | Проверено | `ci.yml`, `release.yml` | Build/test/lint/docker/push — E1/E7; K8s deploy — E8/E9 |
| CI-08 | Секреты через CI/K8s Secrets | Реализовано | Частично | GitHub Secrets, K8s Secret `teammemory-secrets`, `ghcr-pull`, `K8S_KUBECONFIG` | Код/конфиг; фактические значения и доступы не проверялись |
| CI-09 | Документация локального запуска (make/scripts) | Реализовано | Частично | `README.md`, `docs/docker-run.md`, `docs/deployment.md`, `deploy/k8s/README.md`, `deploy/k8s/release.py` | Документы и скрипты есть; Makefile нет |

## Тестирование

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| TST-01 | Unit: бизнес-логика, покрытие более 60% | Реализовано | Проверено | `tests/TeamMemory.UnitTests`, `tests/coverage`, job `unit-coverage` | [unit-coverage.md](unit-coverage.md): локальный прогон 2026-12-07, коммит `f2a05fb`, 41 тест, line coverage 98.85% (431/436), gate self-tests 60.00% fail / 60.01% pass; CI-артефакты `unit-test-results`, `unit-coverage` |
| TST-02 | Integration: REST endpoints, RabbitMQ publisher/consumer, БД | Частично | Частично | `HttpApiChecks.cs`, PostgreSQL/RabbitMQ, `HealthService.Smoke` | E11: REST и CRUD → outbox → настоящий MQ → Dashboard; полный retry/DLQ набор остаётся #20 |
| TST-03 | E2E (опционально): API → Worker → БД + SignalR | Реализовано | Проверено | `deploy/k8s/overlays/cd-test/smoke.yaml`, `docs/metrics-validation.md` | E8/E9: smoke проверяет frontend, auth, SignalR negotiate, consumers, mock LLM, digest и SQL; rollback-check |

## Безопасность

| ID | Требование | Реализация | Проверка | Код/конфиг | Доказательство или задача |
| --- | --- | --- | --- | --- | --- |
| SEC-01 | Аутентификация и авторизация (JWT/OAuth/другое) | Реализовано | Проверено | `Shared.Web/Authentication`, `GroupAccessPolicy.cs`, `ManagedTaskAccess`, webhook secret | E11: подпись/срок initData, Prod/Dev, изоляция двух менеджеров и групп |
| SEC-02 | Валидация входных данных | Реализовано | Частично | `TelegramMessageDto.cs`, `AnalyticsOptions.cs`, `AnalyticsEventInbox.cs`, атрибуты контрактов | Валидация DTO/настроек/событий и встроенная валидация ASP.NET Core есть; отдельного сквозного validation middleware нет |
| SEC-03 | Глобальный middleware обработки исключений | Реализовано | Проверено | `Shared.Web/HttpErrors.cs`, Programs трёх сервисов | E11: безопасный ProblemDetails, 400/409/500/503, отмена/начатый response, webhook 5xx |
| SEC-04 | Rate limiting (опционально) | Опционально | Не проверено | — | Не реализовано; требование необязательное |
| SEC-05 | Секреты через K8s Secrets/CI | Реализовано | Частично | K8s Secret, GitHub Secrets `K8S_KUBECONFIG`/`GHCR_TOKEN`, `deploy/k8s/secret.env.example` | Совпадает с CI-08; фактические доступы не проверялись |

## Уточнённые границы

- **Telegram auth.** Dashboard REST принимает `X-Telegram-Init-Data`, SignalR — `initData` в query string. Development bypass работает только в Development при заданном `MiniApp:DevelopmentManagerId` и отсутствии initData. JWT/OAuth нет; это осознанная альтернатива «другое» из регламента. Ingestion защищает webhook заголовком `X-Telegram-Bot-Api-Secret-Token`. Analytics `/metrics` не имеет отдельной аутентификации и не маршрутизируется публично.
- **Advisory lock vs lease.** `DatabaseSessionLock` — сессионная PostgreSQL advisory-блокировка через DistributedLock.Postgres. Она исключает одновременную работу двух worker/publisher, но не имеет TTL, продления и fencing-токена. Это не lease; требование закрывается задачей #16, текущую защиту нельзя удалять до появления проверенного эквивалента.
- **Kubernetes в Yandex Cloud.** Production — k3s на одной Linux VM в Yandex Cloud, Caddy на 80/443, Kustomize-overlays. Docker Compose остаётся только для локальной разработки; production Compose/SSH-деплой удалён. Live rollout подтверждён E9. Self-hosted runner для автоматического production job ещё не зарегистрирован, поэтому E9 — ручной деплой из digest-образов; branch protection остаётся `UNVERIFIED`.
- **Tracing vs metrics.** Prometheus и OpenTelemetry/Jaeger независимы. `up=1` и успешный scrape не доказывают доставку трасс, а трейс не доказывает корректность метрик. Jaeger использует in-memory storage; ELK проверен отдельно в E10. Процент coverage не измерен.
- **SignalR: отправка vs доставка.** `DigestNotificationWorker` вызывает `IHubContext.SendAsync` и после этого выставляет `SentAtUtc`. Это подтверждает серверную отправку, но не получение и обработку конкретным клиентом. Per-client ack/retry нет; trace context отложенной отправки — #23.

## Что не считается доказательством

- Наличие файла проверки, теста или CI job без фактического запуска.
- Старый PASS на другой ревизии, перенесённый на `context-refactor`.
- Скриншот или замер Jaeger/ELK/coverage, которого нет в репозитории или CI-артефактах.
- `up=1` Prometheus как доказательство работоспособности Worker или БД.
- Успешный `/health` Dashboard как доказательство всей цепочки WebAPI → Worker → БД → SignalR.

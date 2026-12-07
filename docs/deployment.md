# Деплой TeamMemory

Production-контур TeamMemory — **Kubernetes (k3s) на Yandex Cloud VM**.
Docker Compose остаётся только для локальной разработки. Старый production
Compose/SSH-деплой удалён: он не проверял CI для точного тега и не давал
Kubernetes-rollout/smoke.

- Kubernetes-манифесты и runner: [deploy/k8s/README.md](../deploy/k8s/README.md)
- Параметры Yandex Cloud VM и первый запуск: [yandex-cloud-demo.md](yandex-cloud-demo.md)
- Локальный запуск через Compose: [docker-run.md](docker-run.md)

## CI/CD: GitHub Actions

В репозитории два основных workflow:

- `.github/workflows/ci.yml` — на каждый pull request и push в `main`: backend,
  проверка форматирования и анализаторов C#, frontend-lint и сборка, Docker-build
  без публикации, а также Kubernetes render/schema/script tests. Агрегирующий job
  `ci-ok` зависит от всех обязательных job и используется в branch protection.
- `.github/workflows/release.yml` — выпуск по GitHub Release или
  `workflow_dispatch` с тегом: CI gate, сборка и публикация четырёх образов в
  GHCR, проверка на точных release-образах, production-деплой в k3s.

### Release gate

Перед сборкой и пушем job `verify-ci`:

1. Разрешает тег `vX.Y.Z` в точный commit SHA.
2. Через GitHub API находит **последний** push-run `ci.yml` для `main` с этим
   SHA.
3. Требует `status=completed`, `conclusion=success` и успешный job `ci-ok`.
4. Не принимает `release.yml`, `workflow_dispatch` и pull_request runs.
5. Требует, чтобы тег всё ещё указывал на этот SHA в job `build`.

Pending, failure, cancelled, отсутствие run или отсутствие `ci-ok` блокируют
release. Gate выполняется из доверенной ветки `main`, а не из кода тега.

### Сборка и immutable-образы

`build` собирает четыре образа:

- `ghcr.io/range18/teammemory-analytics`
- `ghcr.io/range18/teammemory-dashboard`
- `ghcr.io/range18/teammemory-ingestion`
- `ghcr.io/range18/teammemory-frontend`

Каждый образ получает тег релиза и digest. Production деплоится по
`image@sha256:...`, а не по плавающему тегу. Digest-файлы передаются между
job’ами как artifacts.

### Проверка Kubernetes-деплоя

`deploy-k8s-test` на GitHub-hosted runner:

- поднимает собственный одноразовый k3d-кластер;
- загружает в него **ровно те образы**, которые только что запушены;
- деплоит `deploy/k8s/overlays/cd-test` в namespace `teammemory-cd`;
- использует mock OpenAI-compatible LLM и synthetic Telegram webhook;
- проверяет rollout, RabbitMQ consumers, обработку сообщения, digest и SQL;
- проверяет rollback на заведомо сломанном образе;
- удаляет кластер.

Hosted runner не считается имеющим доступ к чьему-то локальному кластеру: он
явно создаёт свой. Production-кластер находится в Yandex Cloud.

### Production deploy

`deploy-k8s-production`:

- запускается только после успешного test-деплоя;
- включается repository variable `K8S_PRODUCTION_ENABLED=true`; пока runner не
  зарегистрирован, job пропускается и release не падает на заведомо
  недоступном runner’е;
- выполняется на self-hosted runner с меткой `teammemory-k8s` на VM;
- использует environment `production` с ручным подтверждением;
- деплоит digest-pinned образы через `deploy/k8s/release.py`;
- ждёт rollout, consumers и readiness Dashboard/Ingestion/frontend;
- проверяет публичный `https://81-26-181-247.sslip.io/health`;
- при падении делает `kubectl rollout undo` приложений.

Synthetic-проверка в production не запускается. Она уже выполнена на точных
release-образах в test-контуре.

## Kubernetes-манифесты

- `deploy/k8s/base` — общие ресурсы.
- `deploy/k8s/overlays/cd-test` — тестовый namespace, mock LLM, smoke Job.
- `deploy/k8s/overlays/production` — production namespace, Caddy, TLS,
  `hostAliases` для `api.telegram.org`, `imagePullSecrets`.
- `deploy/k8s/release.py` — staged apply:
  infrastructure → database-init → consumers → edge.
- `deploy/k8s/overlays/production/Caddyfile` — маршрутизация:
  `/api/telegram/webhook` → ingestion, `/api/*` и `/hubs/*` → dashboard,
  `/health*` → dashboard, остальное → frontend.

## Секреты

- Production PostgreSQL/RabbitMQ/Telegram/LLM/ACME — Kubernetes Secret
  `teammemory-secrets`, создаётся вручную из
  [`deploy/k8s/secret.env.example`](../deploy/k8s/secret.env.example) командой
  `python deploy/k8s/release.py secrets --mode production --file .local/k8s.env`.
- GHCR pull Secret `ghcr-pull` — если packages приватные. Workflow обновляет
  его при наличии GitHub Secret `GHCR_TOKEN`.
- Kubeconfig self-hosted runner’а — GitHub Secret `K8S_KUBECONFIG`, пишется во
  временный файл с `umask 077` и удаляется после job.
- Значения секретов и токенов не печатаются. `kubectl` не вызывается с
  `-o yaml` для Secret.

## Проверка готовности и failure modes

Успешный `/health` Dashboard **не означает** успешный релиз. Release считается
успешным только если:

- rollout всех Deployment/StatefulSet завершён;
- consumers `TelegramMessageCreated` и `GroupRegistration` подключены;
- synthetic smoke прошёл (в test);
- SQL содержит ожидаемые task/inbox/applied batch;
- публичный HTTPS отвечает (в production).

Если сломан Analytics, RabbitMQ или consumer, а Dashboard `/health` зелёный,
smoke падает. Это ожидаемое поведение.

## Rollback

Автоматически:

```bash
python deploy/k8s/release.py deploy --mode production --images-dir digests --pin digest --rollback-on-failure
```

Вручную:

```bash
python deploy/k8s/release.py rollback --mode production
kubectl -n teammemory rollout history deployment/analytics
```

`rollback-check` в test-контуре доказывает, что сломанный rollout падает,
`kubectl rollout undo` возвращает предыдущую ревизию и smoke снова проходит.

На первом production-деплое истории ревизий нет: автоматический rollback
возможен со второго релиза. Это ограничение фиксируется в отчёте.

## Branch protection

`verify-branch-protection` проверяет через GitHub API, что для `main` required
check = `ci-ok`. Если токена с admin read нет, job пишет `UNVERIFIED` и точную
инструкцию:

Settings → Branches → Add branch protection rule → `main` →
Require status checks to pass before merging → `ci-ok`.

Критерий не считается подтверждённым, пока API не вернул `VERIFIED`.

## Локальная разработка

```bash
docker compose --env-file .env.example -f docker-compose.yml up -d postgres rabbitmq database-init
dotnet run --project src/AnalyticsService
dotnet run --project src/DashboardService
dotnet run --project src/IngestionService
cd frontend && npm ci && npm run dev
```

Проверки на машине с .NET SDK 10 и Docker:

```bash
dotnet format TeamMemory.sln --verify-no-changes
dotnet build TeamMemory.sln
dotnet run --project tests/AnalyticsService.Checks -- --analysis-only
dotnet run --project tests/AnalyticsService.Checks -- --llm-api-only
docker compose -f tests/AnalyticsService.Checks/docker-compose.yml up -d postgres
dotnet run --project tests/AnalyticsService.Checks
cd frontend && npm ci && npm run lint && npm run build
```

Интеграционные проверки создают отдельную временную БД; подробности находятся
в `tests/AnalyticsService.Checks/README.md`.

## Фактические доказательства

Результаты ниже приведены с датой, commit SHA и командой/источником. Это не отчёт о
новом прогоне в текущей ветке: старые PASS не переносятся на новый commit.

| Проверка | Дата и commit | Команда/источник | Результат |
| --- | --- | --- | --- |
| CI: build, `--analysis-only`, PostgreSQL, RabbitMQ, health smoke, frontend, docker, k8s | 2026-12-07, `8a1ded8` | [CI run 47823701205](https://github.com/Range18/TeamMemory/actions/runs/47823701205) | success: `quality`, `backend`, `frontend`, 4 `docker`, `kubernetes`, `ci-ok` |
| CI: build, `--analysis-only`, PostgreSQL, RabbitMQ, frontend, docker | 2026-12-06, `aa1dcc1` | [CI run 47696590829](https://github.com/Range18/TeamMemory/actions/runs/47696590829) | success |
| CI: форматирование, анализаторы, lint, тесты и docker | 2026-12-07, `2123d02` | [CI run 47711268324](https://github.com/Range18/TeamMemory/actions/runs/47711268324) | success: `quality`, `backend`, `frontend`, `docker`, `ci-ok` |
| Release: GHCR build/push + SSH Compose deploy | 2026-12-06, `2ee4198` (v0.3.0) | [Release run 47632522000](https://github.com/Range18/TeamMemory/actions/runs/47632522000) | historical; заменено k3s CD в #24 |
| Release gate + k3d smoke + rollback | 2026-12-07, `c1a7125` (v0.4.0) | [Release run 47715392030](https://github.com/Range18/TeamMemory/actions/runs/47715392030) | success: `verify-ci`, 4 builds, `deploy-k8s-test`; production job skipped, branch protection `UNVERIFIED` |
| Release gate + k3d smoke + rollback (fix) | 2026-12-07, `445aa7b` (v0.4.1) | [Release run 47716706350](https://github.com/Range18/TeamMemory/actions/runs/47716706350) | success: `verify-ci`, 4 builds, `deploy-k8s-test`; production job skipped |
| Production k3s deploy (manual, digest-pinned) | 2026-12-07, v0.4.1 | `deploy/k8s/release.py deploy --mode production --pin digest` | PASS: все pod/rollout ready, consumers attached, `/health` 200, `/` 200, `/api/auth/me` 401, webhook 401 |
| Метрики, HTTP/DB/Worker и живая связка сервисов | 2026-12-07, база `10b3659` | [metrics-validation.md](metrics-validation.md) | PASS в отдельном тестовом окружении |

Историческая запись предыдущих этапов (не подтверждена в текущей ревизии):
`dotnet build TeamMemory.sln` — 0 ошибок; `--analysis-only` — 4/4; полный прогон
`AnalyticsService.Checks` с PostgreSQL — PASS; `npm ci && npm run build`;
`docker compose config`; сборка четырёх Docker-образов; локальный smoke Dashboard
(`/health`, Development-вход, список групп, дайджест, приём `NewTaskReported`).

В этой задаче проверены: release gate, сборка и пуш digest-образов, k3d smoke
и rollback-check, live rollout в k3s, Caddy/ACME на публичном домене, `/health`
и маршрут webhook. Не проверялись: регистрация реального Telegram webhook после
переезда, вызов реального LLM, восстановление backup и фактическое состояние
branch protection. Self-hosted runner для автоматического production job ещё
не зарегистрирован, поэтому production deploy выполнен вручную из digest-образов.

Production Compose-файлы и SSH-скрипты удалены. `docker-compose.yml` — только
локальный сценарий.

Официальные справочники: [порядок запуска Compose](https://docs.docker.com/compose/how-tos/startup-order/),
[reverse proxy Caddy](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy),
[образы .NET](https://learn.microsoft.com/en-us/dotnet/core/docker/container-images).

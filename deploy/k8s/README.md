# TeamMemory в Kubernetes

Production-контур — **k3s на Yandex Cloud VM**. Minikube в проекте больше не
используется: регламент допускает «minikube или Yandex Cloud», а production
разворачивается в Yandex Cloud. Для проверки точных release-образов workflow
поднимает одноразовый **k3d**-кластер на GitHub-hosted runner.

## Что где лежит

| Путь | Назначение |
| --- | --- |
| `deploy/k8s/base` | Общие Deployment/StatefulSet/Service/ConfigMap/Job |
| `deploy/k8s/overlays/cd-test` | Одноразовый тестовый namespace `teammemory-cd`: mock LLM, synthetic smoke, release-образы |
| `deploy/k8s/overlays/production` | Namespace `teammemory`: Caddy + TLS, реальные секреты, `hostAliases` для Telegram Bot API |
| `deploy/k8s/release.py` | Staged apply, smoke, readiness, rollback |
| `deploy/scripts/release_gate.py` | Проверка успешного CI для точного SHA тега |
| `deploy/scripts/check_branch_protection.py` | Проверка required check `ci-ok` |
| `deploy/tests` | Тесты release gate и Kustomize-инвариантов |

## Компоненты

- PostgreSQL 17 StatefulSet, PVC 5 Gi, базы `analytics` и `group_dashboard`.
- RabbitMQ 4.4 StatefulSet, PVC 2 Gi, management/metrics ports.
- `database-init` Job создаёт базы.
- Analytics Deployment — consumer, outbox, `/metrics`; HTTP health у него нет,
  поэтому готовность проверяется через реальные RabbitMQ consumers и smoke.
- Dashboard Deployment — REST, auth, SignalR, digest.
- Ingestion Deployment — Telegram webhook.
- Frontend Deployment — React + nginx.
- Jaeger и Prometheus.
- В test: mock-llm и `k8s-smoke` Job.
- В production: Caddy на `hostPort` 80/443 с Let's Encrypt.

## Секреты

Production-секрет создаётся **один раз вручную** из
[`secret.env.example`](secret.env.example) и не пересоздаётся workflow’ом.
Скрипт сам раскладывает env-поля в ключи, которые ждут поды:

```bash
python deploy/k8s/release.py secrets --mode production --file .local/k8s.env
```

Повторный запуск не меняет существующий Secret. Для осознанной ротации есть
`--replace`.

Для GHCR нужен `ghcr-pull` Secret, если packages приватные. Workflow обновляет
его только при наличии GitHub Secret `GHCR_TOKEN`; иначе Secret должен уже
существовать. Значения секретов не печатаются.

## Первый запуск на Yandex Cloud VM

1. VM: 4 vCPU / 8 GB / 40 GB. В текущем облаке квоты уже увеличены.
2. Установить k3s с отключёнными Traefik и servicelb, чтобы Caddy занял 80/443:
   `--disable traefik --disable servicelb`.
3. Убедиться, что local-path storage class доступен: `kubectl get storageclass`.
4. Создать namespace и Secret:
   ```bash
   python deploy/k8s/release.py secrets --mode production --file .local/k8s.env
   ```
5. Зарегистрировать self-hosted GitHub runner с меткой `teammemory-k8s`.
   Kubeconfig положить в GitHub Secret `K8S_KUBECONFIG`, а не в репозиторий.
6. Добавить в GitHub:
   - Secret `K8S_KUBECONFIG` — kubeconfig runner’а;
   - Secret `GHCR_TOKEN` — read:packages, если GHCR приватный;
   - Secret `BRANCH_PROTECTION_TOKEN` — admin read, если нужно подтвердить
     branch protection;
   - Variable `K8S_PRODUCTION_ENABLED=true` — включает production job;
   - Environment `production` с required reviewers.
7. Запустить Release с тегом `vX.Y.Z`.

Пока runner не зарегистрирован, `K8S_PRODUCTION_ENABLED` остаётся `false`:
release собирает и проверяет образы, но production job пропускается. Это лучше,
чем запускать job, который гарантированно упадёт без runner’а.

## Как проходит Release

1. `verify-ci` разрешает тег в commit SHA и через GitHub API проверяет
   последний push-run `ci.yml` для `main` с этим SHA:
   - run завершён;
   - conclusion `success`;
   - job `ci-ok` успешен.
   Pending/failure/cancelled/отсутствие run блокируют release.
2. `build` собирает и пушит четыре образа с тегом релиза, сохраняет digest.
3. `deploy-k8s-test` на GitHub-hosted runner:
   - поднимает одноразовый k3d;
   - загружает ровно те образы, которые только что запушены;
   - деплоит `overlays/cd-test` в `teammemory-cd`;
   - запускает synthetic smoke и rollback-check;
   - удаляет кластер.
4. `deploy-k8s-production` на self-hosted runner:
   - environment `production` с ручным подтверждением;
   - деплоит `overlays/production` по digest;
   - ждёт rollout, consumers, readiness;
   - проверяет публичный HTTPS;
   - при падении делает `kubectl rollout undo`.

## Smoke

`k8s-smoke` Job проверяет:

- frontend 200;
- Dashboard `/health/live` и `/health/ready`;
- `/api/auth/me` без initData → 401;
- корректный Telegram initData → 200;
- SignalR negotiate;
- consumers `TelegramMessageCreated` и `GroupRegistration` в RabbitMQ;
- `chat_shared` → группа в Dashboard;
- synthetic сообщение → Ingestion → RabbitMQ → Analytics → mock LLM →
  PostgreSQL → digest;
- SQL: ровно одна задача, один inbox-event и один applied batch.

Dashboard `/health` не считается доказательством успешного релиза. Если
Analytics или RabbitMQ сломаны, smoke падает.

## Rollback

- Автоматически: `deploy --rollback-on-failure` для production.
- Вручную:
  ```bash
  python deploy/k8s/release.py rollback --mode production
  ```
- Проверка механики: `rollback-check` деплоит заведомо отсутствующий образ,
  ждёт падения rollout, делает `kubectl rollout undo` и повторяет smoke.

На первом production-деплое истории ревизий ещё нет, поэтому автоматический
rollback возможен со второго релиза. Это ограничение явно фиксируется в отчёте.

## Локальная проверка без кластера

```bash
kubectl kustomize deploy/k8s/overlays/cd-test > /tmp/cd-test.yaml
kubectl kustomize deploy/k8s/overlays/production > /tmp/production.yaml
kubeconform -strict -summary -ignore-missing-schemas /tmp/cd-test.yaml /tmp/production.yaml
python -m unittest discover -s deploy/tests -v
```

## Диагностика

```bash
kubectl -n teammemory get pods,deployments,statefulsets,jobs,svc,pvc
kubectl -n teammemory logs deployment/analytics --tail=200
kubectl -n teammemory logs deployment/dashboard --tail=200
kubectl -n teammemory exec rabbitmq-0 -- rabbitmqctl -q list_queues name consumers messages_ready
```

## Health/readiness и порт 80

Analytics, Dashboard и Ingestion слушают `0.0.0.0:80`, работают как UID/GID 1654, с `allowPrivilegeEscalation: false` и `capabilities.drop: [ALL]`. Pod-local safe sysctl `net.ipv4.ip_unprivileged_port_start=0` разрешает непривилегированному процессу низкие порты внутри сетевого пространства pod; настройки хоста не меняются. Политика кластера должна разрешать этот safe sysctl.

Startup/liveness probes вызывают `/health/live`, readiness — `/health/ready`. Доступность БД/MQ не является причиной провала liveness. Worker имеет тот же набор probes; Prometheus `/metrics` не заменяет readiness. Analytics Service остаётся ClusterIP и не добавляется в публичный proxy. При временной недоступности БД инициализация повторяется, consumer ждёт её завершения до обработки сообщения.

Проверки `release.py health` включают все три приложения. Подробные условия готовности и команды: [health/readiness](../../docs/health-readiness.md).

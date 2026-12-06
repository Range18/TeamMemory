# Проверка issue #9: Prometheus и метрики

Дата: 7 декабря 2026 года. Ветка: `feat/prometheus-metrics`, создана после fast-forward `main`/`origin/main` до `10b3659` (merge PR #26).
Новых CI jobs не добавлялось. Изменения UI, рабочих DB, реальных Telegram/LLM API и рабочего `.env` не выполнялись.

## Выполненные проверки

| Проверка | Результат |
| --- | --- |
| `dotnet build TeamMemory.sln -c Release` | PASS, 0 warnings / 0 errors |
| `dotnet .../AnalyticsService.Checks.dll --metrics-only` | PASS на Windows: временный Kestrel, scrape, HTTP 200/400/401/500, latency, шаблоны маршрутов и отсутствие query secrets |
| Общий `AnalyticsService.Checks` в Linux-контейнере | PASS: весь существующий набор, включая PostgreSQL ORM, дедупликацию, recovery, tracing и новые DB/Worker metrics checks |
| `AnalyticsService.Checks --rabbit-only` в Linux | PASS: реальный RabbitMQ, confirms, persistent identity, redelivery и ack |
| Оба `docker compose ... config --quiet` | PASS на example env-файлах с явно синтетическими заполнителями обязательных секретов |
| `promtool check config /etc/prometheus/prometheus.yml` | PASS в `prom/prometheus:v3.16.0` |
| `kubectl kustomize deploy/k8s/base` + strict Kubernetes v1.35 JSON schemas | PASS, 24 ресурса, включая новый Service Analytics, Prometheus/PVC и plugin ConfigMap |
| `docker build -f src/AnalyticsService/Dockerfile -t teammemory/analytics:metrics-check .` | PASS, Linux build/publish с ASP.NET runtime и prometheus-net |
| `teammemory/analytics:metrics-check --queues` в тестовой сети | PASS, вернул JSON pending-батча, HTTP/bus/workers не запустились |
| `git diff --check` | PASS |

Общий Windows-прогон сначала остановился из-за Windows Application Control на `Telegram.Bot.dll`; политики ОС не менялись. Полный набор был выполнен в Linux-контейнере с mount только каталога собранных checks, без корня репозитория и `.env`.
Локальный PostgreSQL на 5432 не принял тестовые credentials; его данные не изменялись. Для всех успешных DB-проверок использован отдельный PostgreSQL в Docker.
В минимальном ASP.NET образе Npgsql вывел предупреждение об отсутствии `libgssapi_krb5.so.2`; проверки с password authentication прошли, Kerberos не использовался.

## Живая связка сервисов

Использованы отдельные Compose projects `teammemory-metrics-checks` (PostgreSQL 17/RabbitMQ 4.4) и `teammemory-metrics-smoke` (три .NET-сервиса, Python mock LLM, Prometheus 3.16.0).
Сервисы запущены в Production из собранных DLL в Linux ASP.NET runtime; рабочие volumes не подключались. Для stateful E2E созданы только тестовые `metrics_analytics` и `metrics_dashboard` внутри тестового PostgreSQL. Отдельно проверена сборка настоящего Dockerfile Analytics.
Проверка использовала синтетический bot token/webhook secret и deterministic Chat Completions stub, умеющий принимать streaming chunked HTTP от JsonContent.
Синтетическое событие проходило через настоящий Ingestion webhook → RabbitMQ consumer → Analytics/LLM stub → PostgreSQL/outbox → Dashboard consumer.

Prometheus API `/api/v1/query` подтвердил:

```text
up{job="ingestion"}       1
up{job="analytics"}       1
up{job="dashboard"}       1
up{job="rabbitmq"}        1
up{job="rabbitmq-queues"} 1

analytics_batch_process_total{result="applied"}       1
analytics_batch_process_total{result="failed"}        3
analytics_batch_attempts_total                       4
analytics_outbox_delivery_total{result="published"}  1
analytics_backlog_collect_success                    1
rabbitmq_detailed_queue_messages_ready{queue="metrics-smoke-depth"} 2
```

Счётчик failed включает повторные синтетические попытки при настройке HTTP-заглушки; это именно счётчик вызовов обработки, а не число уникальных событий. Код приложения ради заглушки не менялся.
Для queue depth создана отдельная durable очередь без consumer и опубликованы два persistent сообщения. После подтверждения глубины через настоящий RabbitMQ Prometheus endpoint очередь удалена.
Для HTTP дополнительно подтверждены 401 без webhook secret/без initData и изменение `http_requests_total`, а exporter трёх сервисов вернул корректный text format.

## Pending и отказ БД

В тестовой DB одно синтетическое задание переведено в `ready` с `next_attempt_at` на час вперёд. SQL count ready-батчей и Prometheus `tasks_pending_total` оба показали **1**.
Затем остановлен только тестовый PostgreSQL. После реального следующего scrape:

```text
analytics_backlog_collect_success 0
tasks_pending_total              1
up{job="analytics"}              1
```

После возврата тестового PostgreSQL `collect_success` снова стал **1**, а `pending` остался **1**.
Это подтверждает, что scraper не обращается к БД и ошибка снимка не превращает backlog в ложный ноль.

## Воспроизведение и пределы проверки

Команды сборки, unit/integration-прогонов и Compose/Kubernetes запуска описаны в [telemetry.md](telemetry.md#проверки-метрик) и [README проверок](../tests/AnalyticsService.Checks/README.md#метрики).
Полный Linux-прогон использовал команду из README с `--network teammemory-metrics-checks_default`, тестовой connection string и mount собранного каталога checks.
Временные smoke-файлы находятся в игнорируемом `.local/metrics-smoke`; это диагностические артефакты этой сессии, не часть runtime или CI.

Живой rollout в minikube не выполнялся: на момент этой проверки minikube отсутствовал в PATH.
Сейчас minikube удалён из проекта; актуальный K8s-контур — k3s в Yandex Cloud, его проверка
выполняется в Release workflow и не переносит старые PASS на новый commit.
Публичный cloud deploy, новый удалённый CI run и Kerberos не проверялись. Полноценные health/readiness Worker остаются отдельной задачей #17.

После проверки оба временных Compose projects удалены через `down --volumes`; работающих тестовых контейнеров не осталось. Рабочие volumes/БД не удалялись.

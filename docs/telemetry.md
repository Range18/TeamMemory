# Телеметрия TeamMemory

Сервисы отправляют трейсы по OpenTelemetry в Jaeger: от Telegram webhook до отложенной серверной отправки SignalR. Логи Serilog → stdout JSON → ELK описаны в [logging.md](logging.md).

## Prometheus и метрики

Три .NET-сервиса отдают Prometheus text format на `/metrics`. Экспортёр использует `prometheus-net` 8.2.1 и отдельный registry каждого host; OpenTelemetry → Jaeger продолжает работать независимо.
Общий scrape-config для Compose и Kubernetes: [`deploy/k8s/base/prometheus.yml`](../deploy/k8s/base/prometheus.yml).
RabbitMQ запускается с `rabbitmq_prometheus` и отдаёт node metrics на 15692, а глубину очередей — через `/metrics/detailed?family=queue_coarse_metrics&family=queue_consumer_count`.
Эти значения получаются из брокера, а не из числа строк в БД. [Документация RabbitMQ](https://www.rabbitmq.com/docs/prometheus#prometheus-endpoints-metricsdetailed).

### Запуск и доступ

```bash
docker compose up -d --build
docker compose exec prometheus promtool check config /etc/prometheus/prometheus.yml
curl -fsS http://localhost:9090/api/v1/targets
curl -fsS http://localhost:5081/metrics
curl -fsS http://localhost:5080/metrics
curl -fsS http://localhost:5082/metrics
```

Перед запуском заполните локальный `.env` по `.env.example`. Production не регистрирует Telegram webhook автоматически; Development-настройки Ingestion действуют как раньше.
Prometheus UI — `http://localhost:9090`, страница `/targets`: ожидаются пять UP targets — `ingestion`, `analytics`, `dashboard`, `rabbitmq`, `rabbitmq-queues`.
При запуске .NET через `dotnet run` адрес Analytics из launchSettings — `http://localhost:5082`; `ASPNETCORE_URLS`/`--urls` переопределяют адрес. Контейнеры .NET слушают `0.0.0.0:80`; health/readiness описаны в [руководстве](health-readiness.md).
Контейнерный scrape-config предназначен для сервисов в одной Docker/Kubernetes-сети. Для .NET на хосте используйте отдельный scrape-config с доступными из контейнера host-адресами.

В production Prometheus тоже привязан только к loopback. Используйте SSH tunnel:

```bash
ssh -L 9090:127.0.0.1:9090 user@vm-host
```

В Kubernetes Prometheus получает внутренние ClusterIP Services, включая новый Service Analytics. Доступ к UI:

```bash
kubectl -n teammemory port-forward service/prometheus 9090:9090
```

Production разворачивается в k3s по [инструкции](../deploy/k8s/README.md); секреты создаются один раз вручную.
Prometheus имеет PVC 2 GiB в k3s и отдельный named volume в Compose; хранение ограничено 7 днями и 1 GB TSDB (срабатывает более раннее ограничение). На PVC нужен запас под WAL и compaction.
Новый файл enabled_plugins добавляется к существующему RabbitMQ при пересоздании контейнера/pod, без удаления volume.
Prometheus, RabbitMQ 15692 и Analytics `/metrics` не маршрутизируются через публичные Caddy/nginx endpoints. Публиковать их наружу не требуется.

### Метрики приложения

У всех метрик есть постоянный label `service`. Prometheus добавляет `job` и `instance`.
`method` ограничен стандартными HTTP-методами и `OTHER`, `route` — шаблоном endpoint, например `/api/groups/{chatId:long}`, либо `unmatched`. Raw path, query string, токены, chat/task/user/trace IDs в labels не включаются.
Health endpoints и сам scrape исключены из HTTP-метрик и HTTP traces; 4xx/5xx остальных запросов учитываются.

| Метрика | Тип / единица | Labels | Значение |
| --- | --- | --- | --- |
| `teammemory_service_info` | Gauge | — | 1, экспортёр сервиса доступен |
| `http_requests_total` | Counter / запросы | `method`, `route`, `status_code` | Завершившиеся запросы; необработанное исключение учитывается как 500 |
| `http_request_duration_seconds` | Histogram / секунды | `method`, `route`, `status_code` | Время обработки HTTP, с `_bucket`, `_sum`, `_count` |
| `analytics_batch_attempts_total` | Counter / попытки | — | Попытки LLM, записанные через BeginAttempt этим процессом; replay сохранённого ответа не добавляет попытку |
| `analytics_batch_process_total` | Counter / вызовы | `result` | `applied`, `failed`, `needs_review`, `reanalyse`, `retry`, `cancelled`, `error` |
| `analytics_batch_duration_seconds` | Histogram / секунды | `result` | Весь Process: LLM, валидация и БД, включая неуспех |
| `analytics_outbox_delivery_total` | Counter / доставки | `result` | `published` после publish и отметки в БД; `error` либо `cancelled`. At-least-once, не счётчик уникальных бизнес-событий |
| `tasks_pending_total` | **Gauge** / батчи | — | Число AnalysisBatch со `status='ready'`, включая отложенные повторы и текущую обработку до смены статуса |
| `analytics_batches` | Gauge / батчи | `status` | DB-состояния `ready`, `failed`, `needs_review`, `applied`, `skipped` |
| `analytics_inbox_pending` | Gauge / сообщения | — | Inbox с `batch_id IS NULL` и `superseded=false` |
| `analytics_outbox_pending` | Gauge / события | — | Outbox с `published_at IS NULL` |
| `analytics_backlog_collect_success` | Gauge | — | 1 при последнем успешном снимке БД; 0 до первого успеха или после ошибки |
| `analytics_backlog_last_success_timestamp_seconds` | Gauge / Unix seconds | — | Время последнего успешного снимка; 0 до первого |

`tasks_pending_total` сохраняет имя из регламента, но **не является Counter**, несмотря на суффикс `_total`: значение растёт и уменьшается. Здесь task/job означает задание анализа (батч), не число бизнес-задач в `tasks`, сообщений inbox или сообщений RabbitMQ. Для него не применяйте `rate()`/`increase()`.
`result` описывает путь завершения вызова; например, `reanalyse` — запрос повторного анализа, который при исчерпании лимита может сохранить `needs_review`. Фактическое DB-состояние отражается отдельной gauge.
Counter сбрасывается при рестарте процесса; gauges перечитываются из БД и отражают persisted state. При нескольких Analytics pod с одной БД не суммируйте одинаковые backlog snapshots — используйте `max`.

Снимок обновляется BackgroundService вне scrape-запроса, с согласованным RepeatableRead и timeout. Scrape не делает SQL-запросов.
До первого успешного снимка backlog gauges имеют `NaN`. После ошибки остаётся последнее известное значение, collect_success становится 0; timestamp позволяет обнаружить устаревшие данные.
Поэтому `up=1` означает доступность экспортёра, а не работоспособность БД или Worker. Worker имеет отдельные `/health/live` и `/health/ready`; `/metrics` не используется как их подмена. Подробности — в [руководстве](health-readiness.md).

| Env | По умолчанию | Назначение |
| --- | --- | --- |
| `PROMETHEUS_PORT` | `9090` | Loopback-порт UI в Compose |
| `Metrics__RefreshSeconds` | `15`, диапазон 1–300 | Интервал снимка backlog Analytics |
| `Metrics__QueryTimeoutSeconds` | `5`, диапазон 1–30 | Общий timeout одного SQL-снимка |
| `ASPNETCORE_URLS` | Контейнер: `http://0.0.0.0:80` | HTTP listener, в том числе Analytics |

Prometheus scrape interval — 15 секунд, timeout — 5 секунд в общем YAML. Для иной частоты измените этот файл; это не env-подстановка внутри Prometheus.

### Примеры PromQL

```promql
# HTTP requests/sec и доля server errors
sum by (service) (rate(http_requests_total[5m]))
sum(rate(http_requests_total{status_code=~"5.."}[5m]))
  / clamp_min(sum(rate(http_requests_total[5m])), 0.000001)

# p95 HTTP и анализа, секунды
histogram_quantile(0.95, sum by (le, service) (rate(http_request_duration_seconds_bucket[5m])))
histogram_quantile(0.95, sum by (le, result) (rate(analytics_batch_duration_seconds_bucket[5m])))

# Pending jobs и проверка актуальности DB snapshot
max(tasks_pending_total{job="analytics"})
min(analytics_backlog_collect_success{job="analytics"})
time() - min(analytics_backlog_last_success_timestamp_seconds{job="analytics"})

# Ошибки, review и outbox
sum by (result) (rate(analytics_batch_process_total{result=~"failed|needs_review|retry|error"}[5m]))
max(analytics_batches{status="needs_review"})
max(analytics_outbox_pending)

# Фактическая длина каждой RabbitMQ-очереди, включая ready и unacked
max by (vhost, queue) (rabbitmq_detailed_queue_messages)
max by (vhost, queue) (rabbitmq_detailed_queue_messages_ready)
```

Queue labels обозначают реальные ресурсы брокера; сообщения/их ID не становятся labels. Документированный [detailed endpoint](https://www.rabbitmq.com/docs/prometheus#prometheus-endpoints-metricsdetailed) возвращает префикс `rabbitmq_detailed_`.

### Проверки метрик

В существующий `AnalyticsService.Checks` добавлены проверки HTTP и DB/Worker. Отдельных новых jobs в CI нет.

```bash
dotnet build TeamMemory.sln -c Release
dotnet tests/AnalyticsService.Checks/bin/Release/net10.0/AnalyticsService.Checks.dll --metrics-only
docker compose -p teammemory-metrics-checks -f tests/AnalyticsService.Checks/docker-compose.yml up -d --wait
dotnet tests/AnalyticsService.Checks/bin/Release/net10.0/AnalyticsService.Checks.dll --metrics-db-only
```

HTTP-проверка запускает временный loopback Kestrel без DB/MQ/LLM, проверяет 200/400/401/500, длительность, объединение route IDs и отсутствие токенов в labels.
DB-проверка создаёт/удаляет только собственную БД `analytics_metrics_checks_<guid>`, сопоставляет gauges с SQL и проверяет реальные вызовы Worker с подменным анализатором. Настройки тестовой БД — `ANALYTICS_CHECKS_CONNECTION`, как у остальных проверок. Рабочий `.env` не читается.
При Windows Application Control используйте Linux-контейнер и mount только собранного каталога checks, как описано в [README проверок](../tests/AnalyticsService.Checks/README.md).
Фактические результаты реализации находятся в [metrics-validation.md](metrics-validation.md).

### Границы доказательств

- Метрики и трассировки — независимые подсистемы. Успешный scrape `/metrics` не доказывает,
  что трейсы доходят до Jaeger, и наоборот. `up=1` означает доступность экспортёра, а не
  готовность Worker, БД или обработки очереди.
- Jaeger в проекте работает с in-memory storage: после рестарта контейнера трейсы пропадают.
  Реальный синтетический прогон до server send и поиск логов ELK описаны в
  [telemetry-validation.md](telemetry-validation.md). Он не измеряет задержки production.
- Все три сервиса используют общий Serilog и безопасный JSON stdout; опциональный
  [Compose override](../docker-compose.logging.yml) доставляет его через Fluent Bit и
  Logstash в Elasticsearch/Kibana. Конфигурация и поиск: [logging.md](logging.md).
- Покрытие бизнес-логики измеряется отдельным unit-контуром и не входит в
  telemetry-отчёт: [unit-coverage.md](unit-coverage.md).
- Проверки метрик подтверждены в отдельном тестовом окружении 7 декабря 2026 на базе
  `10b3659` ([metrics-validation.md](metrics-validation.md)). На commit `aa1dcc1` они входят
  в общий прогон CI, но отдельного замера или артефакта для этой ревизии нет.

## Быстрый запуск

```bash
docker compose up -d jaeger
docker compose up -d --build
```

Jaeger UI: <http://localhost:16686>.

Если сервисы запускаются через `dotnet run` (не в Docker), Jaeger всё равно должен быть запущен. Адрес по умолчанию — `http://localhost:4317`, его можно переопределить в `.env`:

```text
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
```

## Что попадёт в трейс

```text
telegram webhook
  ingestion: HTTP span
    └─ MassTransit publish
        └─ analytics: consumer + INSERT в inbox
            └─ analytics.batch.process
                ├─ llm.analyze + HTTP к LLM
                ├─ PostgreSQL: задачи и история
                └─ outbox + analytics.outbox.publish
                    └─ MassTransit publish
                        └─ dashboard: consumer + INSERT события/notification
                            └─ dashboard.signalr.send → IHubContext.SendAsync
```

- `ingestion` — HTTP-запрос webhook и публикация события.
- `analytics` — приём события, ожидание батча, вызов LLM, запись задач и outbox.
- `dashboard` — приём события и запись в свою БД.

Связь между фоновыми шагами хранится в `trace_parent` (`inbox_events`, `analysis_batches`, `outbox_messages`). Dashboard дополнительно сохраняет `trace_parent`, `trace_state`, `correlation_id` в `digest_notifications` в одной транзакции с событием. Nullable-колонки добавляются существующим БД; старые записи продолжают отправляться.

`dashboard.signalr.send` — Producer span на объединение chat/date. Основной parent — первое уведомление с валидным W3C context по порядку created_at/event_id; остальные контексты представлены ActivityLinks с event ID, включая отдельные исходные трассы. Объединение разных дат создаёт разные spans. Без сохранённого контекста создаётся корневая трасса. Span содержит число событий, название операции и результат; payload, initData, chat/manager ID не добавляются.

Ошибка отправки оставляет записи pending при rollback. Следующий worker читает сохранённые context/correlation и создаёт новую попытку с теми же причинами. Уведомления остаются at-least-once; повтор возможен после отправки до commit. Авторизация и группы получателей не меняются.

Граница доказательства — завершение серверного `IHubContext.SendAsync`, а не получение сообщения браузером. Клиентского receive-span и trace-метаданных в payload нет.

## Как искать

В Jaeger выберите сервис и нажмите Find Traces. Полезные теги:

| Тег | Где искать |
| --- | --- |
| `telegram.event_id` | конкретное событие из webhook |
| `telegram.chat_id` | все события чата |
| `telegram.message_id` | конкретное сообщение |
| `analytics.batch_id` | обработка батча |
| `analytics.task_id` | события задачи в Dashboard |
| `llm.model` | вызовы конкретной модели |
| `messaging.message_id` | ID сообщения MassTransit |

Пример: в Jaeger в поле Tags введите `telegram.chat_id=-1001234567890`.

## Настройки

| Переменная | По умолчанию | Зачем |
| --- | --- | --- |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | `http://localhost:4317` | адрес OTLP-приёмника Jaeger |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` | протокол OTLP |
| `Telemetry__SamplingRatio` | `1.0` | доля записываемых трейсов, от `0` до `1` |

Для демо удобно писать 100% трейсов. В production при большом потоке можно поставить `Telemetry__SamplingRatio=0.2`. Значение `0` полностью выключает создание новых трейсов.

## Production

Jaeger работает на VM, но UI наружу не публикуется. Смотреть так:

```bash
ssh -L 16686:127.0.0.1:16686 user@vm-host
```

После этого открыть <http://localhost:16686> на своей машине.

Сервисы внутри Compose ходят в Jaeger по адресу `http://jaeger:4317`. Порт `4317` на хост не проброшен.

## Приватность

- Текст Telegram-сообщений и промпты LLM в трейсы не пишутся.
- HTTP-запросы к `api.telegram.org` не трассируются, потому что в URL находится bot token.
- Ключ LLM API передаётся в заголовке и в спаны не попадает.
- SQL-запросы пишутся в виде текста с параметрами, без значений пользовательских данных.

## Ограничения

- Jaeger запущен с in-memory storage: после рестарта контейнера трейсы пропадают. Для истории нужен Badger или Elasticsearch.
- Трасса может быть длинной: Analytics ждёт, пока батч наберётся (`Analytics__IdleSeconds`) или истечёт `Analytics__MaxWaitSeconds`. Это нормально для сквозной цепочки.
- Если Jaeger недоступен, сервисы работают дальше, просто трейсы не отправляются.

## Если трейсов нет

1. Проверить, что контейнер поднят: `docker compose ps jaeger`.
2. Открыть <http://localhost:16686>.
3. Проверить `OTEL_EXPORTER_OTLP_ENDPOINT` у сервиса.
4. Убедиться, что `Telemetry__SamplingRatio` больше `0`.
5. Посмотреть логи сервиса: ошибки экспорта обычно видны там.

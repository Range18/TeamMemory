# Проверка #10: Serilog, ELK и отложенный SignalR

Дата: 7 декабря 2026. Ветка `feat/serilog-elk-signalr-tracing`, база `main@f6c01ab`,
изменения реализации #10 в рабочем дереве. Среда: .NET 10, Windows + Docker Desktop
Linux containers. Это локальная проверка, не результат GitHub CI и не production rollout.

Использованы только отдельные Compose projects, собственные тестовые БД, синтетические
токены/сообщения и mock LLM. Рабочий `.env`, реальные Telegram-чаты и LLM не использовались.

## Команды и результаты

```powershell
dotnet build TeamMemory.sln -c Release
$changed = @(git diff --name-only -- '*.cs') + @(git ls-files --others --exclude-standard -- '*.cs')
dotnet format TeamMemory.sln --no-restore --include $changed --verify-no-changes
docker compose -p teammemory-telemetry-checks -f tests/AnalyticsService.Checks/docker-compose.yml up -d --wait postgres rabbitmq
```

Сборка: 0 warnings, 0 errors. Проверка форматирования затрагивала только изменённые
C#-файлы. Посторонние файлы и их окончания строк не нормализовались.

Windows Application Control не менялся. Checks выполнялись в Linux с mount
только собранных DLL, без исходников или `.env`:

```powershell
$checksPath = (Resolve-Path tests/AnalyticsService.Checks/bin/Release/net10.0).Path
docker run --rm --network teammemory-telemetry-checks_default --entrypoint dotnet --mount "type=bind,source=$checksPath,target=/checks,readonly" --workdir /checks -e 'ANALYTICS_CHECKS_CONNECTION=Host=postgres;Port=5432;Username=teammemory;Password=teammemory' teammemory/analytics:telemetry-10 AnalyticsService.Checks.dll
docker run --rm --network teammemory-telemetry-checks_default --entrypoint dotnet --mount "type=bind,source=$checksPath,target=/checks,readonly" --workdir /checks -e 'ANALYTICS_CHECKS_CONNECTION=Host=postgres;Port=5432;Username=teammemory;Password=teammemory' -e ANALYTICS_CHECKS_RABBIT_HOST=rabbitmq -e ANALYTICS_CHECKS_RABBIT_PORT=5672 teammemory/analytics:telemetry-10 AnalyticsService.Checks.dll --rabbit-only
```

Результат: полный набор PostgreSQL/бизнес-проверок и RabbitMQ checks — PASS.
Отдельный прогон `--telemetry-only` также прошёл. Новые проверки подтверждают:

- Разбираемый JSON stdout для конфигураций трёх сервисов и отсутствие дублирующих providers.
- Возврат валидного HTTP correlation ID, генерацию отсутствующего и замену недопустимого.
- Структурированную ошибку с типом и Activity trace ID; контрольные секреты отсутствуют
  в exception output, scopes, URL/query и полях API key/password/text/prompt.
- Сохранение traceparent/tracestate/correlation вместе с событием и дедупликацию.
- Schema upgrade с существующими строками, повторное применение upgrade и legacy send без context.
- Отправку новым worker и DbContext после `ExecutionContext.SuppressFlow`.
- Общий parent и ActivityLinks для разных причин; retry после ошибки сохраняет причины
  и correlation ID, не подтверждая строки до успешного commit.
- Существующие manager groups и формат `DigestUpdated` сохранены.

Образы всех трёх сервисов собраны из корневого Dockerfile:

```powershell
docker build --target analytics -t teammemory/analytics:telemetry-10 .
docker build --target dashboard -t teammemory/dashboard:telemetry-10 .
docker build --target ingestion -t teammemory/ingestion:telemetry-10 .
python tests/TelemetryService.Smoke/run.py --skip-build --report .local/issue10-evidence.json
```

Результат: PASS. Реальные Fluent Bit 3.2.10, Elasticsearch/Logstash/Kibana 8.17.10
и Jaeger 2.23.0. Создан Kibana Data View `teammemory-logs-*`; поиск по correlationId
вернул 36 записей, включая все три сервиса с тем же traceId. stdout каждого сервиса
проверен как JSON; контрольные секреты отсутствуют также в индексированных логах
и Jaeger trace, включая авторизованный SignalR negotiate с initData в query.

## Реальный пример трассы

Сводка получена smoke-скриптом из ответов Elasticsearch и Jaeger:
[telemetry-smoke.json](validation/telemetry-smoke.json).

```text
correlationId: telemetry-eee55c13c64f4018a50ec2c98beabf68
traceId:       9ef9494e112b41dcb3015afceb232e29

POST /api/telegram/webhook
  → MassTransit TelegramMessageCreated send/receive/process
  → PostgreSQL inbox
  → analytics.batch.process → llm.analyze → mock HTTP
  → PostgreSQL tasks/outbox
  → analytics.outbox.publish → NewTaskReported send/receive/process
  → PostgreSQL event + durable notification
  → dashboard.signalr.send
```

В Jaeger ответ для этого trace ID содержит операции всех этапов, включая outbox
и server send. Пример запроса Kibana Discover:

```text
properties.correlationId : "telemetry-eee55c13c64f4018a50ec2c98beabf68"
properties.traceId : "9ef9494e112b41dcb3015afceb232e29"
```

Это идентификаторы завершённого изолированного прогона. Его контейнеры и volumes
удалены в `finally`, Jaeger in-memory, поэтому живые данные этой проверки уже
недоступны. Новый запуск выдаёт новые идентификаторы; сохранена JSON-сводка,
а не скриншот или полная выгрузка payload.

Предел трассировки — успешный возврат серверного `IHubContext.SendAsync`.
Получение браузером не доказывается, клиентский receive-span не реализован.
Текущая at-least-once семантика допускает повтор после отправки до commit.
ELK проверен в Compose; отдельный rollout ELK в Kubernetes не выполнялся.

После checks удалена собственная инфраструктура:

```powershell
docker compose -p teammemory-telemetry-checks -f tests/AnalyticsService.Checks/docker-compose.yml down --volumes
```

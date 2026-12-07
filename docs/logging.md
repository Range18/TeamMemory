# Serilog → stdout → ELK

Все три .NET-сервиса подключают `AddTeamMemoryLogging` из Shared.Observability.
Единственный logging provider — Serilog 10. JSON-строка содержит `@timestamp`,
`level`, `messageTemplate`, `exceptionType` и `properties`. В properties есть
`service`, `environment`, а внутри запроса/обработки — `correlationId`, `traceId`,
`spanId` при наличии Activity. Команды Analytics CLI по-прежнему возвращают JSON.

## Уровни и приватность

`Logging__LogLevel__Default=Information` задаёт общий порог. Например,
`Logging__LogLevel__Microsoft=Warning` ограничивает framework-логи.
Поддерживаются Trace, Debug, Information, Warning, Error, Critical, None.
При запуске с logging Compose общий уровень также задаётся `LOG_LEVEL`.

Логи используют статические шаблоны, без интерполяции пользовательского текста.
`SafeJsonFormatter` экспортирует значения только проверенных диагностических полей:
идентификаторов событий/батчей, счётчиков, HTTP-кодов, типа ошибки и контекста
телеметрии. Остальные значения заменяются на `[redacted]`; шаблон не рендерится.
Исключения представлены типом, без Message/StackTrace; произвольные scopes и
вложенные объекты не раскрываются. Новое безопасное поле добавляется явно в
`SafeFields`. Это относится и к Debug/Trace: увеличение verbosity не открывает payload.
Не передавайте секреты в идентификаторах корреляции или статических шаблонах.

В JSON не попадают URL/query, auth headers, bot token, initData, ключ LLM,
пароли, тексты сообщений и промпты. OTLP processor удаляет query из HTTP URL;
вызовы Telegram API исключены из HTTP-инструментации, как и раньше.
SQL-параметры не включаются в tracing или EF sensitive data logging.

## Корреляция

HTTP middleware принимает `X-Correlation-ID`: 1–64 ASCII-буквы, цифры, `-`, `_`, `.`.
При отсутствии или нарушении формата генерируется UUID. Ответ возвращает этот header.
Контекст изолирован через AsyncLocal и восстанавливается после обработки.
MassTransit publish filter переносит его в `tm-correlation-id`, consume filter
восстанавливает на время consumer. Старые сообщения используют CorrelationId/MessageId
из MassTransit или новый UUID. Контракты событий не меняются.

Analytics сохраняет корреляцию в inbox, при обработке батча берёт идентификатор
первого сообщения по received_at/event_id, записывает в payload событий outbox,
затем восстанавливает при публикации. Один батч может объединять несколько запросов:
выбранный ID обозначает основной запрос, остальные можно найти по event/batch ID
и исходным traceId. Dashboard сохраняет correlationId и W3C context в durable notification.
Фоновая переоценка риска без входящего HTTP использует собственную корреляцию задачи.

## Запуск ELK

Дополнительный Compose-файл не запускается по умолчанию:

```bash
docker compose -f docker-compose.yml -f docker-compose.logging.yml up -d elasticsearch logstash log-collector kibana
docker compose -f docker-compose.yml -f docker-compose.logging.yml up -d --build analytics dashboard ingestion
```

Обычная конфигурация проекта берётся из локального `.env` по `.env.example`.
Для полностью синтетической проверки без `.env` используйте smoke ниже.
После добавления override сервисы пересоздаются с Docker logging driver `fluentd`.
stdout/stderr выбранных трёх контейнеров поступает в Fluent Bit (forward protocol),
затем JSON по TCP в Logstash и индекс `teammemory-logs-YYYY.MM.dd` Elasticsearch.
Collector не монтирует Docker socket и не читает логи других контейнеров.
`docker compose logs` доступен через локальный cache Docker dual logging.
Доставка асинхронная: недоступный ELK не блокирует приложение; при переполнении
8192-событийного буфера Docker/перезапуске collector логи могут потеряться.
Это диагностический канал, не журнал гарантированной доставки бизнес-событий.

По умолчанию loopback-порты: Kibana 5601, Elasticsearch 9200, collector 24224.
Переопределения: `KIBANA_PORT`, `ELASTICSEARCH_PORT`, `LOG_COLLECTOR_PORT`.
Collector принимает подключения Docker daemon по адресу хоста daemon;
при удалённом Docker нужен доступный именно daemon адрес, а не адрес рабочей станции.

Стек локальный: security Elasticsearch выключена, внешние порты привязаны к 127.0.0.1.
Не публикуйте его в Интернет; для удалённого просмотра используйте SSH tunnel.
Kubernetes по-прежнему получает тот же JSON stdout; этот override разворачивает
ELK только в Compose, не устанавливает отдельный cluster logging agent.

Лимиты RAM: Elasticsearch 1536 MiB (heap 512), Logstash 768 (heap 256),
Kibana 1024 (Node heap 512), Fluent Bit 128. Выделите Docker не менее 6 GiB
для стека вместе с приложениями, PostgreSQL, RabbitMQ и Jaeger.
Данные ELK хранятся в отдельном volume `elk-data`; retention автоматически
не включён. Для долгой работы задайте ILM/очистку индексов и лимит диска.
На Linux Elasticsearch может потребовать `vm.max_map_count=262144` на Docker host.
Production требует отдельной конфигурации auth/TLS и хранения.

## Поиск

В Kibana `http://localhost:5601` создайте Data View `teammemory-logs-*`,
время `@timestamp`, затем откройте Discover. Примеры KQL:

```text
properties.correlationId : "telemetry-example"
properties.traceId : "0123456789abcdef0123456789abcdef"
properties.service : "teammemory-dashboard" and level : "Warning"
```

Используйте идентификаторы из response header и JSON-логов, выберите нужный период времени.
TraceId из properties можно открыть в Jaeger. По correlationId видны webhook,
consumer Analytics, применение батча, outbox, consumer Dashboard и SignalR send.
JSON содержит исходный шаблон и структурированные поля; секретные значения не раскрываются.

## Проверки

```bash
dotnet build TeamMemory.sln -c Release
docker compose -p teammemory-telemetry-checks -f tests/AnalyticsService.Checks/docker-compose.yml up -d --wait
dotnet tests/AnalyticsService.Checks/bin/Release/net10.0/AnalyticsService.Checks.dll --telemetry-only
docker compose -p teammemory-telemetry-checks -f tests/AnalyticsService.Checks/docker-compose.yml down --volumes
python tests/TelemetryService.Smoke/run.py --report .local/issue10-evidence.json
```

Checks создаёт/удаляет собственную БД `dashboard_telemetry_checks_<uuid>`.
При блокировке Windows Application Control запускайте DLL в Linux с mount
только `tests/AnalyticsService.Checks/bin/Release/net10.0`, как в README checks.
Smoke создаёт отдельный Compose project с динамическими портами, синтетическими
секретами, mock LLM, настоящими RabbitMQ/PostgreSQL/Jaeger/ELK. Проверяет создание
Kibana Data View, поиск трёх сервисов по correlationId, traceId и server send span,
JSON stdout и отсутствие контрольных секретов. Рабочий `.env` не читается.
В `finally` удаляются только контейнеры и volumes своего проекта.
Результаты: [telemetry-validation.md](telemetry-validation.md).

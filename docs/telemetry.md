# Трассировка TeamMemory

Сервисы отправляют трейсы по OpenTelemetry в Jaeger. Нужна одна вещь — увидеть в UI весь путь запроса: от Telegram webhook до записи в Dashboard.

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
                        └─ dashboard: consumer + INSERT события
```

- `ingestion` — HTTP-запрос webhook и публикация события.
- `analytics` — приём события, ожидание батча, вызов LLM, запись задач и outbox.
- `dashboard` — приём события и запись в свою БД.

Связь между фоновыми шагами хранится в БД в колонке `trace_parent` (`inbox_events`, `analysis_batches`, `outbox_messages`). Поэтому в Jaeger одна трасса, а не три отдельных.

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

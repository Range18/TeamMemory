# Контракт Analytics → Dashboard

Актуально на 7 декабря 2026 года. Описание сверено с кодом ветки `context-refactor` от `main@aa1dcc1`.

[Вернуться к README сервиса](README.md).

## Транспорт и направление обмена

Текущий API — асинхронные интеграционные события через RabbitMQ/MassTransit. Analytics публикует, Dashboard подписывается. HTTP endpoints для запросов Dashboard к Analytics, обратные команды и ответы сейчас отсутствуют. Dashboard не обращается к таблицам Analytics в текущем коде.

Контракты определены в [Shared.Contracts.Analytics](../../shared/Shared.Contracts/Analytics/AnalyticsEvents.cs), общие поля — в [IntegrationEventBase](../../shared/Shared.Contracts/IntegrationEventBase.cs).

| Тип события | Когда публикуется | `CorrelationId` | `EvidenceEventIds` |
| --- | --- | --- | --- |
| `NewTaskReported` | Принято создание новой задачи | UUID группы анализа строкой | Непустой список UUID сообщений, подтверждающих создание |
| `BlockerDetected` | К задаче добавлен новый блокер | UUID группы анализа строкой | Непустой список UUID сообщений, подтверждающих блокер |
| `TaskAtRisk` | Итоговый риск меняется с `false` на `true`: смысловой риск либо превышение длительности | UUID группы анализа либо задачи при фоновом пересчёте | Новые доказательства при анализе; пустой массив при фоновом пересчёте |
| `TaskUpdated` | Применено изменение существующей задачи; содержит новую версию и итоговый статус | UUID группы анализа строкой | Непустой список UUID сообщений, подтверждающих изменение |

Пространство имён всех четырёх типов — `Shared.Contracts.Analytics`. События наследуют `TaskAnalyticsEvent`, который наследует `IntegrationEventBase`. `NewTaskReported`, `BlockerDetected` и `TaskAtRisk` имеют одинаковый набор полей; `TaskUpdated` добавляет `Version` и `Status`.

## Поля сообщения

| Поле C# | JSON в транспорте | Тип | Семантика |
| --- | --- | --- | --- |
| `EventId` | `eventId` | UUID | Идентификатор события; сохраняется при повторной публикации |
| `OccurredAt` | `occurredAt` | ISO 8601 date-time | Время создания аналитического события в UTC, а не время исходного сообщения или публикации |
| `Source` | `source` | string | Всегда `analytics` для этих событий |
| `CorrelationId` | `correlationId` | string | Идентификатор группы либо задачи по таблице типов выше |
| `TeamId` | `teamId` | string | Команда задачи |
| `TaskId` | `taskId` | UUID | Идентификатор задачи Analytics |
| `Title` | `title` | string | Заголовок задачи на момент формирования события |
| `EmployeeId` | `employeeId` | int64 | Идентификатор сотрудника, полученный из Telegram `SenderId` |
| `Description` | `description` | string | Для новой задачи — заголовок; для блокера — текст блокера; для риска — описание превышения оценки |
| `EvidenceEventIds` | `evidenceEventIds` | UUID[] | Идентификаторы исходных событий Telegram, а не Telegram `MessageId` |
| `Version` | `version` | int | Только `TaskUpdated`: новая версия задачи после применения изменения, не меньше `1` |
| `Status` | `status` | string | Только `TaskUpdated`: `in_progress`, `blocked` или `done` |

Общие поля должны присутствовать; значений `null` контракт не предусматривает. `Version` и `Status` обязательны только для `TaskUpdated`. Для `TaskAtRisk` допустим и используется пустой `evidenceEventIds`. C# `required` задаёт обязательность при создании объекта; Dashboard дополнительно проверяет обязательные поля, `Source = analytics`, числовой `TeamId`, длину `Title`/`Description`, размер и элементы `EvidenceEventIds` (пустой массив допустим) и `Version`/`Status` у `TaskUpdated` в [AnalyticsEventInbox](../DashboardService/Services/AnalyticsEventInbox.cs).

## JSON и маршрутизация

В RabbitMQ используется JSON-envelope MassTransit с `Content-Type: application/vnd.masstransit+json`. Payload находится внутри `message`; имена полей в транспорте — `camelCase`. Это стандартные настройки [сериализатора MassTransit 8.5.12](https://github.com/MassTransit/MassTransit/blob/v8.5.12/src/MassTransit/Serialization/SystemTextJsonMessageSerializer.cs); сервисы их не переопределяют.

Ниже приведены только payload-объекты `message`, без служебного envelope. Они отличаются от PascalCase JSON, который хранится в `outbox_messages.payload` до публикации.

Публикация выполняется по конкретному типу:

```csharp
await bus.Publish(message, type, context => context.MessageId = item.EventId, ct);
```

Имена очередей и привязки создаёт `ConfigureEndpoints`; сервис не задаёт их вручную как часть контракта. Dashboard регистрирует `AnalyticsEventConsumer<NewTaskReported>`, `AnalyticsEventConsumer<BlockerDetected>`, `AnalyticsEventConsumer<TaskAtRisk>` и `AnalyticsEventConsumer<TaskUpdated>`. Для подключения другого подписчика предпочтительно использовать те же типы из `Shared.Contracts` и MassTransit; приведённый payload сам по себе не является полным транспортным сообщением.

## Примеры payload

`NewTaskReported`:

```json
{
  "eventId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  "occurredAt": "2026-11-23T09:00:00+00:00",
  "source": "analytics",
  "correlationId": "22222222-2222-4222-8222-222222222222",
  "teamId": "team-backend",
  "taskId": "11111111-1111-4111-8111-111111111111",
  "title": "Интеграция оплаты",
  "employeeId": 123456789,
  "description": "Интеграция оплаты",
  "evidenceEventIds": ["33333333-3333-4333-8333-333333333333"]
}
```

`BlockerDetected`:

```json
{
  "eventId": "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
  "occurredAt": "2026-11-23T09:10:00+00:00",
  "source": "analytics",
  "correlationId": "44444444-4444-4444-8444-444444444444",
  "teamId": "team-backend",
  "taskId": "11111111-1111-4111-8111-111111111111",
  "title": "Интеграция оплаты",
  "employeeId": 123456789,
  "description": "Нет доступа к API",
  "evidenceEventIds": ["55555555-5555-4555-8555-555555555555"]
}
```

`TaskAtRisk`:

```json
{
  "eventId": "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
  "occurredAt": "2026-11-23T09:20:00+00:00",
  "source": "analytics",
  "correlationId": "11111111-1111-4111-8111-111111111111",
  "teamId": "team-backend",
  "taskId": "11111111-1111-4111-8111-111111111111",
  "title": "Интеграция оплаты",
  "employeeId": 123456789,
  "description": "Calendar duration exceeds estimate × 1.5.",
  "evidenceEventIds": []
}
```

`TaskUpdated`:

```json
{
  "eventId": "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
  "occurredAt": "2026-11-23T09:30:00+00:00",
  "source": "analytics",
  "correlationId": "66666666-6666-4666-8666-666666666666",
  "teamId": "team-backend",
  "taskId": "11111111-1111-4111-8111-111111111111",
  "title": "Интеграция оплаты",
  "employeeId": 123456789,
  "description": "Задача переведена в статус done.",
  "evidenceEventIds": ["77777777-7777-4777-8777-777777777777"],
  "version": 4,
  "status": "done"
}
```

## Доставка и обработка

1. Analytics сохраняет событие в outbox в транзакции изменения задачи. `event_type` содержит имя C#-типа, например `NewTaskReported`.
2. [OutboxPublisher](Processing/OutboxPublisher.cs) получает блокировку издателя и выбирает до 100 событий с `published_at = NULL`, сортируя по `created_at`, затем `event_id`.
3. Событие публикуется через MassTransit; транспортный `MessageId` равен payload `EventId`.
4. После успешного вызова публикации Analytics выставляет `published_at`. Эта отметка не подтверждает бизнес-обработку события Dashboard.
5. После прохода издатель ждёт 2 секунды. При ошибке событие остаётся доступным для следующей попытки.

Семантика доставки допускает повторы. При сбое после отправки, но до сохранения `published_at`, событие будет опубликовано повторно с тем же `EventId`. Dashboard дедуплицирует события по `EventId`: [AnalyticsEventInbox](../DashboardService/Services/AnalyticsEventInbox.cs) вставляет запись в `analytics_events` через `INSERT ... ON CONFLICT(event_id) DO NOTHING` и в той же транзакции создаёт запись `digest_notifications` только при фактической вставке. Повторная доставка не создаёт второе уведомление.

Контракт не обещает глобального порядка обработки событий подписчиком. Полной версии состояния задачи в событии нет; `TaskUpdated` содержит только `Version` и `Status`, а `NewTaskReported`/`BlockerDetected` — заголовок и описание. Поток нельзя считать полноценной репликацией таблицы `tasks`.

[AnalyticsEventConsumer](../DashboardService/Consumers/AnalyticsEventConsumer.cs) принимает `NewTaskReported`, `BlockerDetected`, `TaskAtRisk` и `TaskUpdated`, проверяет событие и сохраняет его. Dashboard настраивает три повторные попытки обработки через 1, 5 и 15 секунд. Сохранённые события попадают в дайджест, который отображается в Mini App, а [DigestNotificationWorker](../DashboardService/Services/DigestNotificationWorker.cs) отправляет клиентам SignalR-событие `DigestUpdated`. Серверный `SendAsync` и отметка `SentAtUtc` подтверждают только передачу в SignalR, но не получение и обработку конкретным клиентом; per-client ack/retry и сохранение trace context для отложенной отправки отсутствуют (задача #23).

## Ограничения и развитие контракта

- Отдельные типизированные события прогресса, изменения оценки, следующего шага, завершения задачи, снятия блокера и снятия риска не публикуются. Изменение существующей задачи передаётся общим `TaskUpdated` с новой версией и итоговым статусом.
- `TaskAtRisk` формируется при незавершённой задаче с оценкой, когда календарная длительность с начала строго превышает `EstimateDays × RiskMultiplier`; по умолчанию множитель равен `1.5`.
- `NewTaskReported` не содержит итоговый статус или оценку, даже если они изменились в той же группе анализа.
- Поля `schema_version` из ответа LLM нет в интеграционных событиях. Это внутренний формат анализа, не версия API для Dashboard.
- Контракты меняются в `shared/Shared.Contracts`. В текущем соглашении проекта новые поля добавляются как nullable; несовместимые изменения вводятся через новую версию namespace. Переименование существующего типа/namespace меняет топологию MassTransit и требует согласованного обновления подписчиков.

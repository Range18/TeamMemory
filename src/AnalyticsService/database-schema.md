# Схема базы данных Analytics Service

Актуально на 8 декабря 2026 года; схема развёрнутой БД отдельно не проверялась. Дополнения v2 к базовой схеме: `analysis_batches.review` (nullable JSONB с отложенными сигналами), `analysis_batches.evidence_batch_id` (nullable UUID исходного батча для подтверждённого исправления) и `tasks.state.risks` (массив текстов смысловых рисков). Колонки добавляются идемпотентным `SchemaUpgrade`; старые состояния без risks получают пустой список.

[Вернуться к README сервиса](README.md).

Хранилище — PostgreSQL; доступ — Entity Framework Core. Источник схемы: [AnalyticsDbContext](Infrastructure/Persistence/AnalyticsDbContext.cs). Названия таблиц и колонок преобразованы в `snake_case`.

## ER-диаграмма

```mermaid
erDiagram
    analysis_batches o|--o{ inbox_events : contains
    analysis_batches o|--o{ task_changes : produces
    tasks ||--o{ task_changes : has_history
    analysis_batches ||..o{ analysis_revisions : has_revisions

    inbox_events {
        uuid event_id PK
        text source_instance
        bigint chat_id
        bigint message_id
        bigint thread_id
        text team_id
        bigint employee_id
        text author
        text text
        timestamptz occurred_at
        timestamptz received_at
        text correlation_id
        jsonb payload
        text trace_parent
        uuid batch_id FK
        bigint message_version
        bigint source_revision
        boolean superseded
        text review_reason
    }

    analysis_batches {
        uuid id PK
        text team_id
        text source_instance
        bigint chat_id
        bigint thread_id
        text status
        timestamptz created_at
        integer attempts
        timestamptz next_attempt_at
        jsonb input
        jsonb result
        text error
        text trace_parent
        integer revision
        bigint sequence
    }

    tasks {
        uuid id PK
        text team_id
        bigint employee_id
        integer version
        jsonb state
    }

    task_changes {
        uuid id PK
        uuid task_id FK
        uuid batch_id FK
        text change_ref
        text action
        jsonb payload
        timestamptz effective_at
        timestamptz recorded_at
    }

    outbox_messages {
        uuid event_id PK
        text event_type
        jsonb payload
        text trace_parent
        timestamptz created_at
        timestamptz published_at
    }

    analysis_revisions {
        uuid id PK
        uuid batch_id
        integer revision
        text action
        text reason
        text actor
        jsonb input
        jsonb result
        timestamptz recorded_at
    }

    external_facts {
        uuid event_id
        text team_id
        text reference
        text kind
        text details
        timestamptz occurred_at
    }
```

`PK` — первичный ключ, `FK` — внешний ключ. Все поля обязательны, кроме перечисленных ниже:

| Таблица | Nullable-поля | Значение `NULL` |
| --- | --- | --- |
| `inbox_events` | `batch_id`, `trace_parent`, `review_reason` | Сообщение ещё не назначено группе; трасса не передана; причина проверки отсутствует |
| `analysis_batches` | `input`, `result`, `error`, `trace_parent` | Вход/результат ещё не сохранён; ошибка отсутствует; трасса не передана |
| `task_changes` | `batch_id` | Изменение создано пересчётом риска вне группы анализа |
| `outbox_messages` | `published_at`, `trace_parent` | Событие ещё не отмечено как опубликованное; трасса не передана |
| `analysis_revisions` | `input`, `result` | Снимок входа/результата для этой ревизии не сохранён |
| `external_facts` | — | Все поля обязательны |

Первичный ключ `external_facts` — составной `(event_id, reference)`. На диаграмме показаны физические FK. `team_id` и `employee_id` — внешние идентификаторы без FK на локальные таблицы команд/сотрудников. `outbox_messages` не имеет FK: связь с задачей и доказательствами хранится внутри JSON события. У `analysis_revisions.batch_id` и `external_facts.event_id` физического FK нет; `evidence_event_ids` также не является SQL-связью.

## Назначение таблиц

| Таблица | Что хранит |
| --- | --- |
| `inbox_events` | Новые и отредактированные Telegram-сообщения, исходный payload, автора, команду, чат, тред, версию ревизии и время получения |
| `analysis_batches` | Группы сообщений, зафиксированный вход LLM, её ответ, число попыток, ревизию и состояние обработки |
| `tasks` | Текущее состояние задачи в JSONB и поля для поиска по команде/сотруднику и проверки версии |
| `task_changes` | Историю изменений с эффективным временем и временем записи |
| `outbox_messages` | Аналитические события, подлежащие отправке в RabbitMQ, и отметку публикации |
| `analysis_revisions` | Аудит ревизий батча: действие, причина, актор, снимки входа/результата |
| `external_facts` | Подтверждённые Git-факты для обогащения контекста по команде и внешней ссылке |

Статусы группы: `ready`, `applied`, `needs_review`, `failed`, `skipped`. Это правила приложения; отдельного PostgreSQL enum или CHECK для статусов модель не задаёт.

Время события `occurred_at` отличается от времени приёма `received_at`. `task_changes.effective_at` для LLM-изменений — максимальное время сообщения-доказательства, `recorded_at` — время записи истории.

## Содержимое `tasks.state`

Состояние сериализуется из [TrackedTask](Analysis/AnalysisModels.cs) в `snake_case`:

```json
{
  "id": "11111111-1111-4111-8111-111111111111",
  "team_id": "team-backend",
  "employee_id": 123456789,
  "title": "Интеграция оплаты",
  "status": "blocked",
  "next_step": "Получить доступ к API",
  "estimate_days": 2,
  "started_at": "2026-11-20T09:00:00+00:00",
  "last_activity_at": "2026-11-23T09:00:00+00:00",
  "at_risk": false,
  "version": 3,
  "blockers": ["Нет доступа к API"],
  "risks": [],
  "external_references": ["https://github.com/Range18/TeamMemory/pull/25"]
}
```

`next_step` и `estimate_days` могут быть `null`. Статусы задачи: `in_progress`, `blocked`, `done`. Оценка задаётся в календарных днях. Плоские колонки `id`, `team_id`, `employee_id`, `version` дублируют соответствующие значения JSON и синхронно записываются сервисом.

Другие JSONB-поля:

- `inbox_events.payload` — исходный `TelegramMessageCreated` или `TelegramMessageEdited` с исходными именами C#-полей, например `EventId` и `ChatId`. Необязательные `ReplyToMessageId` и `ReplyToMessage` сохраняют reply-связь и снимок исходного сообщения без добавления колонок;
- `analysis_batches.input` — `AnalysisInput`: `batch_id`, `team_id`, `source_instance`, `chat_id`, `thread_id`, `messages`, `context_messages`, `tasks`, `input_schema_version`, `revision`, `task_history`, `participants`, `external_objects`, `truncations`. Новые сообщения содержат необязательный `reply_to_message_id`. Контекст содержит `message_id`, необязательный `event_id`, автора, текст, время, причины подбора `reasons`, флаги `content_unavailable`/`text_truncated` и `task_ids`. В старых снимках дополнительные поля могут отсутствовать;
- `analysis_batches.result` — `AnalysisResult`: `schema_version`, `changes`, `ambiguities`, в v2 также `candidates`; изменения могут содержать `depends_on`;
- `analysis_batches.review` — `DeferredAnalysis`: отложенные `changes`, `candidates`, `reasons`; наличие review не меняет терминальный статус applied и не задерживает очередь;
- `task_changes.payload` — `AnalysisChange`, а для `set_risk` — объект `{ "at_risk": true/false }`;
- `outbox_messages.payload` — сериализованное аналитическое событие с исходными именами C#-полей, например `EventId` и `TaskId`;
- `analysis_revisions.input`/`result` — снимки входа и результата на момент решения по батчу;
- `external_facts.details` — сериализованное Git-событие, обрезанное до 8000 символов.

## Ограничения и индексы

| Объект | Назначение для запросов | Правило |
| --- | --- | --- |
| `inbox_events.event_id` | Дедупликация доставки и поиск события | PK |
| `ix_inbox_message_revision` | Дедупликация ревизий одного Telegram-сообщения | UNIQUE `(source_instance, chat_id, message_id, message_version, source_revision)` |
| `task_changes(batch_id, change_ref)` | Уникальность изменения внутри группы | UNIQUE; для `batch_id = NULL` не дедуплицирует пересчёты риска |
| `ix_inbox_pending` | Поиск необработанных сообщений при формировании батча по idle/max-wait | Индекс по `inbox_events.received_at` |
| `ix_inbox_batch` | Загрузка сообщений батча и FK-поиск | Индекс по `inbox_events.batch_id` |
| `ix_batches_ready` | Выбор батчей, у которых наступило время следующей попытки | Индекс по `analysis_batches.next_attempt_at`; фильтр `status = 'ready'` и порядок по `created_at`, `sequence` выполняет запрос |
| `ix_batch_queue` | Порядок очереди в рамках `(team_id, source_instance, chat_id, thread_id)` | Индекс по `(team_id, source_instance, chat_id, thread_id, created_at, sequence)` |
| `ix_tasks_team_employee` | Кандидаты задач по команде и исполнителю | Индекс по `tasks(team_id, employee_id)` |
| `ix_outbox_pending` | Выбор самых старых неопубликованных событий | Индекс по `outbox_messages.created_at`; фильтр `published_at IS NULL` и порядок `created_at, event_id` выполняет запрос |
| `ix_external_facts_scope` | Поиск Git-фактов по команде и внешней ссылке | Индекс по `external_facts(team_id, reference)` |
| `analysis_revisions(batch_id, recorded_at)` | История ревизий батча в порядке времени | Индекс EF по `(batch_id, recorded_at)` |
| FK `task_changes.task_id` | Связь истории с задачей | EF создаёт индекс по FK; `DeleteBehavior.NoAction` |

FK `inbox_events.batch_id → analysis_batches.id`, `task_changes.batch_id → analysis_batches.id`, `task_changes.task_id → tasks.id` используют `DeleteBehavior.NoAction`: каскадного удаления нет.

`tasks.version` и `analysis_batches.status`/`analysis_batches.revision` — токены конкурентного доступа EF Core. Изменения задач, история, outbox и перевод группы в `applied` сохраняются одной транзакцией. Расчёт риска сохраняет состояние, историю и своё событие также одной транзакцией. Приём сообщения выполняется в транзакции под advisory xact lock по идентичности `(source_instance, chat_id, message_id)`.

## Обновление схемы, ревизии и внешние факты

При старте `AnalyticsStore.Initialize` берёт advisory lock инициализатора, вызывает `EnsureCreatedAsync`, затем в отдельной транзакции выполняет идемпотентный [SchemaUpgrade](Infrastructure/Persistence/SchemaUpgrade.cs). Пустая БД создаётся по EF-модели; существующая полная схема не пересоздаётся. Это не EF-миграции: `SchemaUpgrade` только добавляет недостающие колонки, таблицы и индексы и не исправляет произвольную частичную или несовместимую схему.

`SchemaUpgrade` добавляет в `inbox_events` колонки `message_version`, `source_revision`, `superseded`, `review_reason`, `trace_parent`; в `analysis_batches` — `revision`, `trace_parent` и identity-колонку `sequence`; в `outbox_messages` — `trace_parent`. Он также создаёт уникальный индекс `ix_inbox_message_revision`, индекс очереди `ix_batch_queue`, таблицы `analysis_revisions` и `external_facts` и индекс `ix_external_facts_scope`. Старые уникальные индексы inbox по `(chat_id, message_id, source_instance)` заменяются индексом с версией и ревизией.

`inbox_events.message_version` — версия сообщения (для редактирования используется время Telegram), `source_revision` — номер ревизии источника (Telegram `UpdateId`), `superseded` — признак вытесненной ревизии, `review_reason` — причина обязательной ручной проверки (например, `edited_message_requires_review` или `source_clock_in_future`). Повторная доставка того же `EventId` или той же пары версий отсекается; более новая ревизия помечает старые как `superseded`.

`analysis_batches.revision` — номер ревизии входа, `sequence` — монотонный identity-ключ для стабильного порядка очереди. Таблица `analysis_revisions` хранит историю решений по батчу: номер ревизии, действие, причину, актора, снимки входа/результата и время записи. Таблица `external_facts` хранит подтверждённые Git-факты по ключу `(event_id, reference)` и используется для обогащения контекста, а не для автоматического изменения задач.

Снимок входа `analysis_batches.input` имеет `input_schema_version` и содержит `revision`, `thread_id`, `task_history`, `participants`, `external_objects`, `truncations`. Старые сохранённые входы читаются с отсутствующими дополнительными секциями; автоматического обогащения старого снимка при рестарте нет. Правила контекста и восстановления описаны в [руководстве](../../docs/analytics-context-and-recovery.md).

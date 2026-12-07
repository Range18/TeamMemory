# REST задач и Users (#11)

Источник требований: [issue #11](https://github.com/Range18/TeamMemory/issues/11),
объединяющая CRUD, Users, безопасные ошибки и HTTP integration suite.
Реализация не меняет интерфейс Mini App.

## Владельцы данных и доступ

Analytics владеет `tasks`, `task_changes`, `outbox_messages` и REST `/api/tasks`.
Dashboard владеет Users, группами и правами менеджеров. Оба HTTP-сервиса используют
один валидатор Telegram initData и authentication handler из `Shared.Web`.
В Production нужен действительный `X-Telegram-Init-Data`; JWT не добавляется.

Analytics пересылает этот header в настроенный сервером Dashboard `/api/groups`.
Dashboard повторно проверяет подпись и возвращает только группы менеджера из своей БД.
Analytics проверяет доступ по этим группам, без прямого доступа к БД Dashboard.
Адрес задаётся `TaskApi__DashboardUrl` (HTTP origin с завершающим `/`), таймаут — 5 секунд,
redirects запрещены. Неуспешная/недоступная проверка не разрешает операцию.
Права не кэшируются между запросами. Клиентские managerId/teamId не принимаются.

`chatId` при создании/фильтрации — выбранная группа, не доказательство доступа.
TeamId вычисляется сервером через существующий `Analytics:ChatTeams`, по умолчанию
равен chatId. Группы, объединённые одной серверной TeamId mapping, дают доступ к одной
команде. Существующий контракт Dashboard требует числовую TeamId для дайджестов.
`employeeId` — назначенный менеджером внешний Telegram ID сотрудника; назначение
не создаёт пользователя и не даёт сотруднику прав менеджера.

## Контракт

JSON — camelCase. Незнакомые поля тела отвергаются (400). Все маршруты требуют auth.

| Операция | Запрос | Результат |
| --- | --- | --- |
| Создание | `POST /api/tasks`, UUID в `Idempotency-Key` | 201, Location и задача; идентичный повтор — 200 с текущей задачей |
| Список | `GET /api/tasks?chatId=-100&page=1&pageSize=50&includeArchived=false` | 200: `items`, `page`, `pageSize`, `hasMore` |
| Карточка | `GET /api/tasks/{uuid}` | 200; архивная карточка тоже доступна владельцу |
| Изменение | `PATCH /api/tasks/{uuid}` | 200 с новой версией; устаревшая версия — 409 |
| Архив | `DELETE /api/tasks/{uuid}?version=3` | 204; повтор архива — 204 без новой истории/события |

Отсутствующая или чужая карточка — 404, без раскрытия её существования.
Запрос списка/создания с недоступным chatId — 403. Без auth — 401.
`page`: 1–1 000 000, `pageSize`: 1–100, по умолчанию 50.
Список упорядочен по UUID; это обычная offset pagination, без snapshot между страницами.

POST принимает `chatId` (ненулевой long), `title` (1–2000 символов, не только пробелы),
`employeeId` (положительный long), необязательные `nextStep` (до 2000 символов),
`estimateDays` (конечное число >0 и ≤3650). Стартовый статус — `in_progress`, версия 1.
UUID ключа становится ID задачи. Ключ связан с подписанным автором и исходным телом;
тот же ключ с другими данными — 409. Параллельные повторы сериализуются advisory lock;
создание истории/события не повторяется. Рекомендуется сохранять ключ до успешного ответа.

PATCH требует `version`; разрешены `title`, `employeeId`, `status`, `nextStep`,
`estimateDays`, `clearNextStep`, `clearEstimate`. Статусы: `in_progress`, `blocked`, `done`.
Пропущенные/null поля не изменяют значение; для удаления nextStep/estimate используются
соответствующие clear-флаги. Одновременный clear и новое значение — 400.
Пустой PATCH, смена TeamId/ID, неизвестные поля и неверные значения — 400.
Переход из состояния с открытыми блокерами в статус, отличный от blocked, — 409;
разрешение блокеров остаётся существующей операцией Analytics.

Архивирование сохраняет задачу, историю и связи. Архив исключается из обычного списка,
LLM-кандидатов и переоценки риска. PATCH архива — 409; восстановления/физического удаления
в этом контракте нет. `includeArchived=true` доступен только в пределах тех же прав.

Примеры (INIT_DATA — подписанное значение Telegram, не записывать в shell history/логи):

```bash
curl -X POST http://localhost:5082/api/tasks \
  -H "X-Telegram-Init-Data: $INIT_DATA" \
  -H "Idempotency-Key: 85197e5d-6a14-49b0-b792-663bb3f0302c" \
  -H 'Content-Type: application/json' \
  -d '{"chatId":-100,"title":"Проверить сборку","employeeId":7,"estimateDays":2}'

curl http://localhost:5082/api/tasks?pageSize=10 -H "X-Telegram-Init-Data: $INIT_DATA"
curl -X PATCH http://localhost:5082/api/tasks/85197e5d-6a14-49b0-b792-663bb3f0302c \
  -H "X-Telegram-Init-Data: $INIT_DATA" -H 'Content-Type: application/json' \
  -d '{"version":1,"nextStep":"Проверить отчёт"}'
curl -X DELETE 'http://localhost:5082/api/tasks/85197e5d-6a14-49b0-b792-663bb3f0302c?version=2' \
  -H "X-Telegram-Init-Data: $INIT_DATA"
```

## Атомарность и LLM

Задача, изменение истории с `actor_telegram_id` и событие outbox записываются
одной транзакцией. Version — EF concurrency token; конфликт откатывает всё и возвращает 409.
REST и LLM работают с одной задачей/версией. Ручные изменения входят в LLM TaskHistory;
LLM со старым snapshot получает существующий AnalysisConflict и переанализируется.
Последнее время активности не уменьшается при ручном изменении.

Создание публикует `NewTaskReported`, изменение/архив — `TaskUpdated` через существующий
outbox и MassTransit. `TaskUpdated.Archived` — совместимое дополнительное bool-поле,
по умолчанию false для прежних событий. Остальные поля/статусы сохранены.
REST-события не имеют сообщений-доказательств, поэтому `evidenceEventIds=[]`.
Dashboard сохраняет их через существующий inbox; EventId остаётся ключом дедупликации.
Доставка at-least-once, повтор транспорта не создаёт вторую запись Dashboard.

## Users и обновление схемы

`Dashboard.users`: `telegram_id` bigint PK (уникальный, >0), `created_at_utc`,
`last_seen_at_utc`. Имен, usernames, текстов initData, token или произвольного профиля
здесь нет. Telegram ID используется как стабильный внутренний ключ.
`group_managers.manager_telegram_id` ссылается на users с `ON DELETE RESTRICT`;
связь с группой по-прежнему удаляется каскадно при удалении группы.

Пользователь создаётся/обновляется только после проверки подписи, либо при обработке
доверенной регистрации группы из RabbitMQ. Поддельный, просроченный, слишком большой
или некорректный initData не изменяет Users. Development bypass не считается подтверждённым
профилем и сам не создаёт Users; в Production он запрещён.
UPSERT по Telegram ID обеспечивает идемпотентность и конкурентный вход;
lastSeen обновляется через GREATEST, createdAt не перезаписывается.

Аддитивный `users-schema.sql` создаёт Users и backfill из group_managers с сохранением
всех связей. Общий DashboardSchema применяет его и digest-schema под advisory lock
в транзакции. Analytics SchemaUpgrade добавляет `tasks.archived`, `create_fingerprint`
и `task_changes.actor_telegram_id`, старые JSON читаются с Archived=false.

Индексы: Users PK — вход/UPSERT и FK; group_managers PK `(chat_id, manager_telegram_id)`
и индекс manager ID — проверка прав/список групп; tasks `(team_id, archived, id)` —
фильтрация/пагинация; прежний `(team_id, employee_id)` остаётся для аналитики.
Сотрудники Analytics связаны с Users только внешним Telegram ID: cross-database FK нет.

## Ошибки и маршрутизация

Все три сервиса подключают общий IExceptionHandler и ProblemDetails.
В ответе — безопасный title/status, `traceId`, `correlationId`; в header — `X-Correlation-ID`.
Валидация — 400, ожидаемый конфликт — 409, недоступная зависимость — 503,
ошибка Telegram upstream — 502, неизвестная ошибка — 500.
Тексты исключений, stack trace, URL Telegram и конфигурация клиенту не возвращаются.
Неизвестная обработанная HTTP-ошибка логируется один раз с контекстом.
Ошибка webhook publisher остаётся 5xx, чтобы Telegram повторил update.

Отмена клиентом учитывается отдельно (499, когда ответ ещё можно изменить).
Уже начатый response нельзя переписать в ProblemDetails; ошибка может оборвать соединение.
HTTP middleware не обрабатывает исключения последующих hub-методов SignalR.
401/403 сохраняют смысл; корректные ответы и отдельный health JSON не меняются.

Compose передаёт Analytics тот же `Telegram__BotToken`, что и Dashboard,
и `TaskApi__DashboardUrl=http://dashboard:80/`. Для `dotnet run` задайте эти параметры
явно через env (пример в `.env.example`). Kubernetes использует тот же Secret bot token.
Frontend nginx и Kubernetes nginx/Caddy направляют только `/api/tasks` и `/api/tasks/*`
в Analytics; остальные REST-маршруты остаются у Dashboard. Порт контейнера — 80.

## Проверки

```bash
dotnet build TeamMemory.sln -c Release
docker compose -p teammemory-http-checks -f tests/AnalyticsService.Checks/docker-compose.yml up -d --wait
dotnet tests/AnalyticsService.Checks/bin/Release/net10.0/AnalyticsService.Checks.dll --http-only
python tests/HealthService.Smoke/run.py
docker compose -p teammemory-http-checks -f tests/AnalyticsService.Checks/docker-compose.yml down --volumes
```

HTTP suite использует реальные Program/TestServer трёх сервисов, подписанный синтетический
initData, фиксированное время, отдельные PostgreSQL БД и подменные Telegram/publisher.
Рабочий `.env` отключён через `TEAMMEMORY_DISABLE_DOTENV=1` и изолированный content root.
Полный существующий CI backend включает suite; контейнерный smoke дополнительно проверяет
nginx → Analytics → Dashboard, outbox → настоящий RabbitMQ → Dashboard и прежние health/SignalR.
Данные очищаются в finally, параллельные запуски используют уникальные БД/projects.
При Windows Application Control запускайте DLL в Linux с mount только каталога сборки.
Фактические результаты: [tasks-api-validation.md](tasks-api-validation.md).

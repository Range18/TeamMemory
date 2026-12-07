# Проверка реализации #11

7 декабря 2026 года, ветка `feat/tasks-users-http-api` от `main@8554f41`,
изменения реализации в рабочем дереве. Среда: .NET 10, Windows и Docker Desktop
с Linux containers. Это локальные результаты; GitHub CI и production rollout не запускались.

## Выполненные проверки

```powershell
dotnet build TeamMemory.sln -c Release
$changed = @(git diff --name-only -- '*.cs' | Where-Object { Test-Path -LiteralPath $_ }) + @(git ls-files --others --exclude-standard -- '*.cs')
dotnet format TeamMemory.sln --no-restore --include $changed --verify-no-changes
docker compose -p teammemory-http-checks -f tests/AnalyticsService.Checks/docker-compose.yml up -d --wait postgres rabbitmq
```

Сборка: 0 warnings, 0 errors. Форматирование ограничено изменёнными C#-файлами.
Windows Application Control не менялся; тесты запускались в Linux с mount только DLL:

```powershell
$checksPath = (Resolve-Path tests/AnalyticsService.Checks/bin/Release/net10.0).Path
docker run --rm --network teammemory-http-checks_default --entrypoint dotnet --mount "type=bind,source=$checksPath,target=/checks,readonly" --workdir /checks -e 'ANALYTICS_CHECKS_CONNECTION=Host=postgres;Port=5432;Username=teammemory;Password=teammemory' teammemory/analytics:http-11 AnalyticsService.Checks.dll --http-only
docker run --rm --network teammemory-http-checks_default --entrypoint dotnet --mount "type=bind,source=$checksPath,target=/checks,readonly" --workdir /checks -e 'ANALYTICS_CHECKS_CONNECTION=Host=postgres;Port=5432;Username=teammemory;Password=teammemory' teammemory/analytics:http-11 AnalyticsService.Checks.dll
docker run --rm --network teammemory-http-checks_default --entrypoint dotnet --mount "type=bind,source=$checksPath,target=/checks,readonly" --workdir /checks -e 'ANALYTICS_CHECKS_CONNECTION=Host=postgres;Port=5432;Username=teammemory;Password=teammemory' -e ANALYTICS_CHECKS_RABBIT_HOST=rabbitmq -e ANALYTICS_CHECKS_RABBIT_PORT=5672 teammemory/analytics:http-11 AnalyticsService.Checks.dll --rabbit-only
```

Результат HTTP suite и полного PostgreSQL/бизнес/телеметрия набора — PASS.
RabbitMQ checks — PASS. Новые HTTP-проверки используют настоящие entrypoints и middleware,
а не отдельную копию маршрутов, с заменой background workers, Telegram и publisher:

| Сценарий | Результат |
| --- | --- |
| initData отсутствует, подпись неверна, auth_date просрочен/в будущем | 401, Users не создаются |
| Development bypass | Разрешён только в Development; неверный initData не обходит проверку |
| Десять конкурентных входов одного пользователя | Одна запись Users; права не появляются автоматически |
| Старая БД: удалена Users, сохранены группы/связи, schema upgrade запущен дважды | Backfill восстановил пользователей и FK без потери связей |
| Несуществующий пользователь в group_managers | Отклонён PostgreSQL foreign key |
| Два менеджера и две группы | Список/карточка/дайджест не раскрывают чужие данные |
| connect-request с подменным Bot API | Успех 200, отказ upstream 502 без секретов |
| Три конкурентных POST с одним ключом | Один 201, два 200, одна задача/история/outbox |
| Недопустимые поля, чужой chatId, отсутствующий UUID | 400/403/404 |
| Конкурентный PATCH одной версии | Один 200, один 409; история/outbox не дублируются |
| DELETE/повтор DELETE, архивный GET/список | 204/204; архив сохранён, скрыт из обычного списка и LLM |
| Ручная задача и история в LLM; ручное изменение во время анализа | Старый snapshot отклонён, повторный анализ применён к свежей версии |
| Outbox → MassTransit in-memory → настоящий Dashboard inbox | События сохранены, повторная доставка дедуплицируется |
| 400/409/500/503 ProblemDetails | Без секретов/stack trace, traceId/correlationId совпадают с контекстом |
| Неизвестная обработанная ошибка | Одна error-запись с correlation ID |
| Отмена клиентом и ошибка после начала ответа | Отмена не становится 500; начатый ответ не переписывается в ProblemDetails |
| Webhook с подменным publisher | 2xx после успеха; 503 после отказа публикации; неверный webhook secret — 401 |

В полном прогоне также проходят прежние сценарии дедупликации, replies, edits,
истории/контекста, очередей батчей, транзакций, crash recovery, outbox, метрик,
health/readiness и durable SignalR context из #10.

## Настоящие контейнеры, proxy и RabbitMQ

```powershell
docker build --target analytics -t teammemory/analytics:http-11 .
docker build --target dashboard -t teammemory/dashboard:http-11 .
docker build --target ingestion -t teammemory/ingestion:http-11 .
python tests/HealthService.Smoke/run.py
```

Образы собраны успешно. Расширенный smoke пересобирает текущие образы, создаёт
собственный project `teammemory-health-<uuid>` с динамическими портами, настоящими
PostgreSQL/RabbitMQ, nginx и mock LLM. Результат — PASS:

```text
PASS: authenticated task CRUD through nginx, server-side membership and optimistic concurrency
PASS: REST archive event reached Dashboard via real RabbitMQ
PASS: frontend REST, auth and SignalR handshake through nginx
PASS: SignalR delivers DigestUpdated after retry
PASS: graceful shutdown cancels active processing; all services exit 0
```

Проверены все пять операций через frontend proxy с подписанным синтетическим initData,
повтор POST, конфликт PATCH и реальная доставка события архива в дайджест.
Предыдущие DB/MQ outages, readiness recovery без рестартов, неготовая БД при старте,
недоступная LLM, CLI и graceful shutdown тоже прошли.

Конфигурация Kubernetes проверена рендером overlays и существующими тестами:

```powershell
$env:PYTHONPATH = (Resolve-Path .local/health-pydeps).Path
python -m unittest deploy.tests.test_manifests deploy.tests.test_release_gate
```

22 проверки — OK. Обновлён контракт маршрута `/api/tasks` к Analytics; внутренний
`/metrics` не открывается через frontend. Живой rollout Kubernetes/Caddy не выполнялся.
ELK/Jaeger e2e из #10 отдельно не повторялся; его unit/DB checks входят в полный прогон,
новый REST Analytics также подключён к ASP.NET Core OpenTelemetry instrumentation.

Рабочий `.env`, реальные чаты, Telegram API и LLM не использовались. UI не менялся.
Smoke очищает собственные контейнеры/volumes в finally, checks удаляют уникальные БД.
Оставшаяся собственная инфраструктура удаляется командой:

```powershell
docker compose -p teammemory-http-checks -f tests/AnalyticsService.Checks/docker-compose.yml down --volumes
```

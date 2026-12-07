# Проверки хранения Analytics Service

Unit-тесты бизнес-логики и порог покрытия вынесены в отдельный проект
`tests/TeamMemory.UnitTests`; запуск без БД, RabbitMQ и внешнего LLM:

```powershell
python tests/coverage/run_unit_coverage.py
```

Состав покрытия, исключения и фактические результаты:
[docs/unit-coverage.md](../../docs/unit-coverage.md). Ниже описаны консольные
integration checks, которые по-прежнему запускаются в CI.

Health/readiness проверяются режимом `--health-only` и общим автономным набором. Проверка реальной AMQP-аутентификации входит в `--rabbit-only`. Полный smoke реальных контейнеров, отказов зависимостей, SignalR и завершения: `python tests/HealthService.Smoke/run.py`. Условия и результаты — [в отчёте issue #17](../../docs/health-readiness-validation.md).

## Метрики

`--metrics-only` запускает изолированный HTTP-host и проверяет `/metrics`, HTTP success/error/duration, bounded route labels и отсутствие query secrets в экспорте.
`--metrics-db-only` создаёт отдельную БД `analytics_metrics_checks_<guid>`, проверяет SQL snapshot gauges и обработку батчей с подменным анализатором, затем удаляет эту БД.
Обе проверки также включены в существующие соответствующие режимы общего прогона; новые CI jobs не добавлялись.

```text
dotnet build TeamMemory.sln -c Release
dotnet tests/AnalyticsService.Checks/bin/Release/net10.0/AnalyticsService.Checks.dll --metrics-only
docker compose -p teammemory-metrics-checks -f tests/AnalyticsService.Checks/docker-compose.yml up -d --wait
```

Если Windows Application Control блокирует зависимости, общий прогон можно выполнить в Linux на изолированной тестовой инфраструктуре:

```text
docker run --rm --network teammemory-metrics-checks_default --mount "type=bind,source=<ABSOLUTE_CHECKS_BIN>,target=/checks,readonly" --env "ANALYTICS_CHECKS_CONNECTION=Host=postgres;Port=5432;Username=teammemory;Password=teammemory" mcr.microsoft.com/dotnet/aspnet:10.0-noble dotnet /checks/AnalyticsService.Checks.dll
```

`<ABSOLUTE_CHECKS_BIN>` — абсолютный путь к `tests/AnalyticsService.Checks/bin/Release/net10.0`. Корень репозитория и рабочий `.env` не монтируются.
Для брокерной проверки добавьте `--env ANALYTICS_CHECKS_RABBIT_HOST=rabbitmq --env ANALYTICS_CHECKS_RABBIT_PORT=5672` и режим `--rabbit-only`.
После проверки: `docker compose -p teammemory-metrics-checks -f tests/AnalyticsService.Checks/docker-compose.yml down --volumes` — удаляются только данные этого тестового проекта.

Фактические результаты метрик: [docs/metrics-validation.md](../../docs/metrics-validation.md) (7 декабря 2026, база `10b3659`). Старые ограничения/результаты ниже относятся к предыдущим этапам разработки.

Расширенные сценарии контекста, очередей, ревизий, редактирований, сбоев и Dashboard перечислены в [матрице 38 сценариев](scenario-matrix.md). Локальное выполнение в Windows не подтверждено: Application Control блокирует запуск. Фактическое доказательство для CI: [run 47696590829](https://github.com/Range18/TeamMemory/actions/runs/47696590829) (2026-12-06, `aa1dcc1`) — job `backend` успешно выполнил `--analysis-only`, полный прогон с PostgreSQL и `--rabbit-only`. Это не локальный прогон и не заменяет PASS по каждой строке.

Для настоящего RabbitMQ используется отдельный режим `--rabbit-only`, случайная тестовая очередь и publisher confirms. Адрес задаётся переменными `ANALYTICS_CHECKS_RABBIT_HOST`, `ANALYTICS_CHECKS_RABBIT_PORT` (5673), `ANALYTICS_CHECKS_RABBIT_USER` и `ANALYTICS_CHECKS_RABBIT_PASSWORD` (teammemory). Корневой `.env` не читается. PostgreSQL-проверки дополнительно создают отдельные БД для проверки старой схемы и Dashboard; база из пользовательской строки подключения не изменяется.

Консольные интеграционные проверки используют настоящий PostgreSQL и не требуют LLM или RabbitMQ. Проверяются дедупликация при параллельной доставке, привязка чата, три условия формирования групп, изоляция тредов и команд, восстановление снимка, применение задач вместе с историей и outbox, откат при конфликте версии, повторы, риск и блокировки между соединениями. Для проверки издателя outbox используется MassTransit с транспортом в памяти.

Перед подключением к БД проверяются ограничения входного DTO и настроек: обязательные поля, границы длины и чисел, NaN/Infinity и зависимости между параметрами.

Reply-проверки охватывают преобразование Telegram-сообщения в снимок, ответы внутри батча и на старые сообщения, приоритет сохранённого текста, запасной снимок, отсутствие текста, дедупликацию контекста, границы источника/чата/команды, ограничения размера, чтение старых снимков и запрет ссылаться на контекст как на новое доказательство. Подменный HTTP API проверяет фактическое присутствие reply-связи и исходного текста в запросе LLM. PostgreSQL-сценарий дополнительно проверяет сохранение и восстановление reply-контекста, обновление задачи другого участника и отсутствие повторных изменений при дубликатах.

Также проверяется поиск `.env` в родительском каталоге, приоритет переменных процесса и привязка отрицательного Telegram ChatId к команде. Используется временный файл с тестовыми значениями; корневой `.env` и реальные ключи не читаются.

Также проверяются последовательности изменения задач, отсутствие изменений входного снимка при отклонении группы, версии, события и временные отметки. Для запуска только проверок валидации и применения изменений, без PostgreSQL:

```powershell
dotnet run --project tests/AnalyticsService.Checks/AnalyticsService.Checks.csproj -- --analysis-only
```

HTTP-анализатор проверяется с подменным `HttpMessageHandler`: endpoint, модель, Bearer-заголовок, JSON-режим, разбор ответа, HTTP-ошибки, неполный ответ, отмена и тайм-аут. Реальная LLM и API-ключ для проверок не нужны. Только HTTP-проверки можно запустить отдельно:

```powershell
dotnet run --project tests/AnalyticsService.Checks/AnalyticsService.Checks.csproj -- --llm-api-only
```

Из корня репозитория:

```powershell
docker compose -f tests/AnalyticsService.Checks/docker-compose.yml up -d postgres
dotnet run --project tests/AnalyticsService.Checks/AnalyticsService.Checks.csproj
```

По умолчанию используется `localhost:5433`, пользователь и пароль `teammemory`. Для другого сервера задайте переменную `ANALYTICS_CHECKS_CONNECTION` со строкой подключения. Пользователю нужно право создания БД.

Проверки создают отдельную БД с уникальным именем `analytics_orm_checks_<guid>` и удаляют её в `finally`. База из переданной строки подключения не изменяется. При аварийном завершении процесса тестовая БД может остаться на сервере.

## HTTP API и Users (#11)

`--http-only` поднимает настоящие Program/TestServer Dashboard, Analytics и Ingestion.
Проверяет подписанный initData, Production/Development, группы/дайджесты, connect-request
с подменным Telegram, webhook с подменным publisher, CRUD/конкурентные версии,
Users/backfill/FK, outbox и конфликт LLM со свежими ручными изменениями.
Каждый запуск создаёт собственные PostgreSQL БД и удаляет их в finally.
Полный прогон без флагов включает suite, поэтому он запускается существующим CI backend.
Внешние Telegram/LLM не используются, рабочий `.env` отключён в test host.
Контракт и команды: [tasks-api.md](../../docs/tasks-api.md).

## Проверки телеметрии (#10)

`--telemetry-only` проверяет JSON stdout трёх сервисов, correlation headers,
исключение синтетических секретов и durable context SignalR в отдельной БД PostgreSQL.
Сценарии: schema upgrade, дубликаты событий, ActivityLinks при объединении,
retry после ошибки, новый worker с разрывом execution context и legacy notifications.
Проверки также включены в обычный полный прогон. Команды ELK/Jaeger и ограничения:
[logging.md](../../docs/logging.md), [telemetry-validation.md](../../docs/telemetry-validation.md).

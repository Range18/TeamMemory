# Health/readiness и порт 80

Реализация issue [#17](https://github.com/Range18/TeamMemory/issues/17). Все три .NET-сервиса слушают `0.0.0.0:80` в контейнерах. Локальные адреса `dotnet run` из launchSettings и внешние loopback-порты Compose (`5080`, `5081`, `5082`) сохраняются.

## Контракт endpoints

| Endpoint | Поведение |
| --- | --- |
| `/health/live` | 200, если HTTP-процесс отвечает; не проверяет DB/MQ/LLM |
| `/health/ready` | 200 только после старта приложения, завершения инициализации и запуска необходимых фоновых компонентов, при доступных обязательных зависимостях; иначе 503 |
| `/health` | Совместимый liveness endpoint: 200 и JSON `{"status":"ok"}` |
| `/metrics` | Независимый Prometheus exporter; доступность метрик не означает readiness |

| Сервис | Обязательные зависимости и компоненты |
| --- | --- |
| Analytics | Инициализированная схема PostgreSQL, подключение к БД, RabbitMQ, работающие циклы AnalysisWorker и OutboxPublisher |
| Dashboard | Инициализированная схема PostgreSQL, подключение к БД, RabbitMQ, цикл DigestNotificationWorker |
| Ingestion | RabbitMQ; зависимости от PostgreSQL нет |

Readiness включает состояние MassTransit и отдельное AMQP-соединение с настроенными credentials/vhost. Проверка только TCP-порта недостаточна. У publisher-only Ingestion состояние MassTransit может оставаться started после отключения брокера; отдельная проба закрывает этот случай. Пробное соединение не создаёт очередей и закрывается после проверки.

Инициализация схемы выполняется в фоне с повтором после ошибки. Kestrel и `/health/live` доступны при первоначальном отказе БД или MQ. HTTP API до инициализации возвращает 503, а consumers ждут её завершения до выполнения бизнес-обработки, не расходуя retry на отсутствие таблиц. После восстановления зависимостей сервис становится ready без перезапуска. При остановке readiness снимается.

LLM не является зависимостью readiness: Analytics продолжает принимать события в durable inbox, фиксировать попытки и повторять анализ по действующим правилам. Недоступность LLM не должна перезапускать контейнеры или исключать обработчик очереди из сервиса. Ошибки модели видны в состояниях заданий и метриках. Это не гарантия успешного анализа при недоступном API.

Публичные health-ответы не содержат connection strings, секретов и исключений провайдеров. `Degraded` от MassTransit также соответствует HTTP 503.

## Настройки и ограничения времени

| Env | По умолчанию | Значение |
| --- | --- | --- |
| `Health__ProbeTimeoutSeconds` | 2 | Общий предел отдельной DB/AMQP-пробы, включая завершение соединения; диапазон 1–10 |
| `Health__InitializationTimeoutSeconds` | 30 | Предел одной попытки инициализации схемы, 1–300 секунд |
| `Health__InitializationRetrySeconds` | 2 | Пауза между неудачными попытками инициализации, 1–30 секунд |

DB и AMQP health-checks запускаются параллельно. Значение тайм-аута пробы должно быть меньше `timeoutSeconds` Kubernetes readiness probe (по умолчанию 3 секунды). При увеличении значения необходимо согласовать тайм-ауты инфраструктуры.

MassTransit запускается без блокирующего ожидания брокера; готовность контролируется отдельно. Остановка bus ограничена 15 секундами, стандартные shutdown-настройки сервисов сохранены. Фоновые циклы и LLM-запрос получают cancellation при остановке.

## Порт и права контейнера

- Сервисы работают как непривилегированный `app` (UID/GID 1654 в текущих .NET-образах).
- Compose сбрасывает все Linux capabilities и включает `no-new-privileges`; Kubernetes задаёт `runAsNonRoot`, UID/GID 1654, `allowPrivilegeEscalation: false`, `capabilities.drop: [ALL]`.
- Safe sysctl `net.ipv4.ip_unprivileged_port_start=0` применяется **в сетевом пространстве контейнера/pod**, разрешая non-root процессу порт 80 без capabilities. Настройки хоста не меняются. Политика Kubernetes должна разрешать этот safe sysctl.
- При прямом `docker run` вне Compose можно явно передать `--sysctl net.ipv4.ip_unprivileged_port_start=0 --cap-drop=ALL --security-opt no-new-privileges:true`.
- Обновлены отдельные Dockerfile, общий Dockerfile, Compose, Kubernetes Services/probes, nginx, Caddy, Prometheus и deployment/smoke-скрипты. Mock LLM сохраняет собственный порт 8080.
- Analytics остаётся внутренним ClusterIP; публичный маршрут к его служебным endpoints не добавляется. В Compose диагностический порт 5082 привязан к loopback.

Kubernetes startup и liveness используют `/health/live`. Использование `/health/ready` как startup-пробы приводило бы к перезапуску исправного процесса при долгом отказе DB/MQ. Readiness использует отдельный `/health/ready`.

CLI Analytics `--queues` / `--batch` сохраняет прежнюю семантику: команды не запускают HTTP listener, MassTransit или фоновых работников. Команда регистрации Telegram webhook остаётся отдельной; smoke запускает сервисы в Production с синтетическими настройками и не регистрирует реальный webhook.

## Проверки

```powershell
dotnet build TeamMemory.sln -c Release
dotnet format TeamMemory.sln --verify-no-changes --no-restore
dotnet run -c Release --project tests/AnalyticsService.Checks -- --health-only
python tests/HealthService.Smoke/run.py
python -m unittest deploy.tests.test_manifests deploy.tests.test_release_gate
```

Для manifest tests нужны `kubectl` и PyYAML. Для smoke нужны Docker и Python; дополнительных Python-пакетов smoke не требует. `--skip-build` использует заранее собранные тестовые образы `:health-17`.

Smoke создаёт уникальный Compose project, собственные DB/MQ, volume, mock LLM и случайные loopback-порты. Явный пустой `smoke.env` исключает загрузку рабочего `.env`. Проверяются холодный старт без БД, потеря/возврат DB/MQ, LLM retry, реальные REST и SignalR через nginx, CLI и остановка при активном анализе. В `finally` удаляются только ресурсы собственного project. Проверки включены в существующий backend job CI.

Результаты текущей реализации: [отчёт](health-readiness-validation.md). Развёртывание в рабочий Kubernetes-кластер не выполнялось.

# Проверка issue #17

Дата: 7 декабря 2026 года. Ветка: `feat/health-readiness-ports`, создана после fast-forward `main` / `origin/main` до `e1b5cc4`.

## Результаты

| Проверка | Результат |
| --- | --- |
| Release-сборка решения | PASS: 0 warnings, 0 errors |
| Полная проверка `dotnet format ... --verify-no-changes` | PASS; рабочие окончания строк приведены к уже заданному в репозитории LF |
| HTTP `--health-only` в Linux | PASS: startup/retry, gating API, DB/MQ, Degraded → 503, lifecycle Worker, тайм-аут и отсутствие provider secrets в ответе |
| Полный `AnalyticsService.Checks` на отдельном PostgreSQL в Linux | PASS: существующий набор, включая recovery, tracing, metrics и новые health-проверки |
| `--rabbit-only` на настоящем RabbitMQ | PASS: confirms/redelivery/ack и новая проверка неверного AMQP-пароля с восстановлением готовности без consumer |
| Compose smoke с настоящими образами | PASS: весь сценарий `tests/HealthService.Smoke/run.py --skip-build` |
| UID и capabilities .NET-процессов | PASS: UID 1654, CapEff = 0, порт 80 доступен, namespace sysctl = 0 |
| Первоначально недоступная БД | PASS: live = 200, ready = 503; сервисы остаются теми же процессами; очередь дождалась инициализации, задача появилась в дайджесте |
| Потеря/восстановление PostgreSQL | PASS: Analytics/Dashboard ready = 503 при отказе и 200 после возврата; live = 200 |
| Потеря/восстановление RabbitMQ | PASS: все три ready = 503 при отказе и 200 после возврата; без рестарта процессов |
| Потеря/возврат mock LLM | PASS: попытка сохранена, Analytics live/ready = 200, retry дошёл до дайджеста |
| Frontend REST и SignalR | PASS: nginx → auth 401/200, дайджест, negotiate, JSON handshake, получение настоящего DigestUpdated через long polling |
| CLI `--queues` | PASS: вернул JSON и завершился без HTTP listener и hosted workers |
| Завершение во время 30-секундного LLM-запроса | PASS: все три .NET-контейнера завершились с кодом 0 до 25-секундной границы проверки |
| Отдельные Dockerfile Analytics, Dashboard, Ingestion | PASS: три образа собраны |
| Окончательная конфигурация frontend nginx | PASS: образ собран, `nginx -t` успешен |
| Kubernetes manifests и release helpers | PASS: 22 Python-теста, включая render overlays, порт 80, probes и security context |
| Compose `config --quiet` | PASS на `.env.example` с явно синтетическим bot token |
| `git diff --check` | PASS |

## Условия и пределы проверки

Windows Application Control запретил загрузку DLL консольных checks. Политики ОС не менялись; выполнение подтверждено в Linux-контейнере с mount только каталога собранных checks, без корня репозитория и рабочего `.env`.

Проверки использовали отдельный Compose project `teammemory-health-checks` для общего integration suite; smoke создавал уникальные `teammemory-health-<uuid>` с собственными DB/MQ/volume. Все сообщения, Telegram ID, токены и LLM-ответы — синтетические. Рабочие volumes, БД, чаты и внешние Telegram/LLM API не использовались.

Промежуточный строгий тест с порогом непривилегированных портов 1024 выявил, что добавление NET_BIND_SERVICE в bounding set Docker не сохраняет effective capability non-root процесса после exec. Окончательная конфигурация не добавляет capabilities: используется namespaced safe sysctl. Повторный полный smoke подтверждает фактический non-root bind к 80 с CapEff = 0.

Промежуточный отказ RabbitMQ выявил, что publisher-only MassTransit health не снимает readiness Ingestion. Это исправлено отдельной AMQP-пробой с credentials/vhost, затем проверено отказом/восстановлением брокера и неверным паролем.

Kubernetes-манифесты отрендерены и проверены локально; применение к рабочему кластеру, реальный rollout и внешняя регистрация webhook не выполнялись. GitHub CI изменён, но удалённый pipeline в этой сессии не запускался. Интерфейс приложения и бизнес-правила задач не менялись.

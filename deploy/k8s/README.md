# TeamMemory в minikube

Реализация Kubernetes-части [issue #8](https://github.com/Range18/TeamMemory/issues/8).
Манифесты не меняют Compose, исходники .NET/React, схемы событий и рабочее облако.
Все команды выполняются из корня репозитория. Скрипту нужен Python 3.11+ без сторонних пакетов.

## Что разворачивается

| Ресурс | Назначение | Данные / доступ |
| --- | --- | --- |
| PostgreSQL 17 StatefulSet | Базы `analytics`, `group_dashboard` | PVC 5 Gi, Service 5432 |
| RabbitMQ 4.4 StatefulSet | MassTransit, management API | PVC 2 Gi, стабильный `rabbit@rabbitmq-0`, Services 5672/15672 |
| `database-init` Job | Идемпотентное создание двух баз | Не очищает существующие таблицы |
| Analytics Deployment | Consumer, анализ, outbox | Отдельный Generic Host, без HTTP |
| Dashboard Deployment | REST, авторизация, SignalR | Внутренний Service 8080 |
| Ingestion Deployment | Telegram webhook → RabbitMQ | Внутренний Service 8080 |
| Frontend Deployment | React и Kubernetes nginx-конфигурация | Service 80; `/api/telegram/webhook` → Ingestion, `/api/` и `/hubs/` → Dashboard |
| Jaeger Deployment | OTLP 4317 и UI 16686 | In-memory, трейсы теряются при рестарте |
| Demo: mock-llm + smoke Job | Детерминированный анализ и проверка потока | Только синтетические данные, без Telegram/LLM API |

Все Services — внутренние ClusterIP/headless; NodePort, LoadBalancer и публичного Ingress нет.
Frontend доступен через port-forward. Nginx использует DNS Kubernetes, а не Docker resolver.
API и SignalR идут через один origin; URL SignalR с подписанным initData не пишется в nginx access log.
Pod не получают service-account token; у всех контейнеров заданы requests/limits и время завершения.
.NET-контейнеры остаются non-root. У инфраструктурных образов сохраняются штатные entrypoint/права для инициализации volumes.

## Предварительные условия

- Docker Desktop с работающим Linux engine либо Docker Engine на Linux.
- `minikube`, `kubectl` с Kustomize, Python 3.11+ в PATH.
- Доступ к registry образов, NuGet и npm для сборки. Профилю выделяется 4 CPU и 6 GiB RAM; свободного места нужно больше суммарных 7 GiB PVC из-за образов и сборок.
- Дефолтные minikube addons `storage-provisioner` и `default-storageclass` включены. Проверка: `minikube -p teammemory addons list`.

Скрипт использует выделенный профиль/context `teammemory` и namespace `teammemory`; **не использует текущий kubectl context**.
Для другого изолированного окружения добавляйте `--profile NAME` перед подкомандой во всех командах.
`start` может изменить текущий context самим minikube, но дальнейшие операции всегда указывают context явно.

## Быстрый запуск синтетического демо

```text
python deploy/k8s/minikube.py start
python deploy/k8s/minikube.py build
python deploy/k8s/minikube.py secrets --demo
python deploy/k8s/minikube.py deploy --demo
python deploy/k8s/minikube.py smoke --restart-stateful
python deploy/k8s/minikube.py status
```

`build` собирает четыре существующих Dockerfile прямо в image store minikube: отдельные `image load`/push не нужны.
Теги — `teammemory/{analytics,dashboard,ingestion,frontend}:k8s-local`, pull policy — IfNotPresent.
Повторный `deploy` перезапускает приложения, чтобы они получили заново собранные локальные образы и env.

`secrets --demo` генерирует случайные пароли БД/MQ, Erlang cookie, webhook secret и **нерабочий синтетический bot token**.
Значения передаются в Secret через stdin, не печатаются и не сохраняются в файл.
Повторный запуск setup при существующем Secret завершается ошибкой: нельзя случайно поменять пароль уже инициализированного volume.
Обычный повторный запуск — `build` при изменении кода, затем `deploy --demo`; команду `secrets` повторять не нужно.

`deploy` применяет Kustomize по метке `teammemory.io/stage`:

1. Namespace, ConfigMaps, Services, PostgreSQL, RabbitMQ, Jaeger и demo LLM; ожидает rollout.
2. Пересоздаёт только завершённый/старый `database-init` Job, ждёт его успешного завершения.
3. Применяет/перезапускает Analytics и Dashboard, ждёт rollout и реальные consumers очередей `TelegramMessageCreated` и `GroupRegistration` в RabbitMQ.
4. Применяет/перезапускает Ingestion и frontend. При неуспехе предыдущего этапа следующие ресурсы не применяются.

Порядок нужен при первом старте: публикация до создания durable bindings может потерять событие.
При обновлении уже существующий Ingestion продолжает работать; это не реализация zero-downtime/атомарного релиза.
`apply -k` всего каталога вручную пригоден для просмотра желаемого состояния, но **не заменяет** staged deploy на пустом кластере.

## Проверка REST, SignalR и сохранности

Smoke выполняется Kubernetes Job внутри demo-профиля. Он:

1. Проверяет frontend, HTTP 401 без initData и `/api/auth/me` с корректной подписью синтетического токена. Development bypass выключен.
2. Выполняет настоящий SignalR negotiate, авторизованный WebSocket upgrade и JSON handshake через nginx.
3. Посылает синтетический `chat_shared` в настоящий webhook и ждёт зарегистрированную группу через REST.
4. Посылает сообщение дважды, проверяя webhook secret и одинаковый EventId; mock LLM возвращает изменение с действительным evidence ID/автором.
5. Ждёт `DigestUpdated` через SignalR и **ровно одну** задачу/событие в дайджесте. Отдельно проверяет SQL: одна задача, inbox-запись и applied-батч в Analytics.
6. Публикует persistent marker в отдельную durable RabbitMQ-очередь. С `--restart-stateful` перезапускает PostgreSQL/RabbitMQ и приложения-consumers, после чего повторно проверяет данные и marker; затем удаляет только marker-очередь.

Проверка отклоняется для Secret/конфигурации live-окружения. Внешние Telegram/LLM API не вызываются.
Mock принимает только сообщения с префиксом `K8S smoke ` и не является заменой настоящей модели.
Синтетические записи БД остаются для диагностики и исчезнут при явном удалении окружения.
Без `--restart-stateful` smoke проверяет тот же поток и marker без перезапуска StatefulSets.
Сбойный Job сохраняется с логами; следующий запуск создаёт новый run ID. Неуспешный прогон может оставить свою `k8s-smoke-*` marker-очередь.

```text
kubectl --context teammemory -n teammemory port-forward service/frontend 8088:80
kubectl --context teammemory -n teammemory port-forward service/jaeger 16686:16686
```

Открыть frontend: `http://localhost:8088`, Jaeger: `http://localhost:16686`.
Обычный браузер без подписанного Telegram initData получит 401 при запросе данных — это ожидаемо.
Проверку авторизованных REST/SignalR выполняет smoke; подмена UI или обход auth не требуется.

## Секреты и реальные интеграции

Используйте **другой профиль** для реального bot token/LLM и никогда не запускайте там demo smoke.
Скопируйте `secret.env.example` в игнорируемый `.local/k8s.env`, заполните значения локально.
Пароли с `;`/кавычками корректно экранируются в Npgsql connection strings. Файл — простые `KEY=value`, без shell expansion, многострочных значений и повторяющихся ключей.

```text
python deploy/k8s/minikube.py --profile teammemory-live start
python deploy/k8s/minikube.py --profile teammemory-live build
python deploy/k8s/minikube.py --profile teammemory-live secrets --file .local/k8s.env
python deploy/k8s/minikube.py --profile teammemory-live deploy
```

`base/config.yaml` содержит только несекретные env-настройки: DB/MQ host, telemetry, параметры анализа и LLM endpoint/model.
Для своего endpoint/model создайте отдельный Kustomize overlay поверх base с patch ConfigMap; применяйте такой overlay теми же этапами.
Основной скрипт поддерживает два готовых варианта — base и demo. Не патчьте ConfigMap перед `deploy`: base может вернуть значения из манифеста.
Secret содержит DB/MQ/Telegram/LLM credentials; workloads получают только нужные им ключи через secretKeyRef.
Обновление существующих DB/MQ credentials требует согласованной ротации в приложении и хранилищах; изменение одного Secret не меняет пользователя в существующей БД/брокере.
Ограничьте доступ к Kubernetes Secret/RBAC и файлу локальных значений; base64 в API Secret — не шифрование.

Оба профиля работают в Production. Ни старт pod, ни deploy **не регистрируют Telegram webhook**.
Для реального Telegram отдельно настройте внешний HTTPS origin/tunnel на frontend, SecretToken и `WEBHOOK_BASE_URL`, затем явно выполните maintenance-команду Ingestion `--register-telegram-webhook` по инструкции существующего деплоя.
Не запускайте два окружения с одним реальным ботом. Публичный Ingress/TLS и автоматический CD входят в отдельную задачу #24.

## Probes и оставшаяся зависимость

Dashboard/Ingestion используют существующие `/health/live` и `/health/ready`, с startupProbe для долгого старта; readiness MassTransit отражает состояние bus.
Startup/liveness не подменяют проверку SQL-запроса, а PostgreSQL пока не включён в Dashboard readiness.
Для PostgreSQL/RabbitMQ используются штатные exec probes, для Jaeger — TCP UI, для frontend/mock LLM — HTTP.
Analytics **не имеет HTTP-host**, поэтому фиктивных HTTP/TCP/process probes нет. Его Kubernetes Ready означает только запущенный контейнер; проверка реального consumer в deploy и E2E smoke дают дополнительное подтверждение работы.
Полноценные HTTP/probes Worker, DB readiness и переход сервисов с 8080 на 80 остаются [задачей #17](https://github.com/Range18/TeamMemory/issues/17). Её нельзя считать выполненной этими манифестами.
Grace period .NET pod — 60 секунд: больше текущих timeout завершения хостов (30/45 секунд); Kubernetes посылает SIGTERM непосредственно существующему dotnet entrypoint.

## Остановка и удаление

```text
python deploy/k8s/minikube.py stop
python deploy/k8s/minikube.py deploy --demo
```

`stop` останавливает workloads/Jobs, сохраняя namespace, Secret и PVC. Для продолжения использовать тот же профиль и режим base/demo.
`minikube -p teammemory stop` также сохраняет профиль и его диски, но останавливает сам кластер.
Default StatefulSet PVC retention — Retain: удаление/перезапуск pod и scale-to-zero не удаляют volumes.
Minikube hostPath storage предназначено для одного локального узла, не заменяет production storage/backup.

**Удаление данных необратимо:** `python deploy/k8s/minikube.py destroy --destroy-data` удаляет namespace вместе с PVC и Secrets.
`minikube -p teammemory delete` удалит и профиль/его storage. `kubectl delete -k ...` тоже удаляет Namespace, поэтому это **не** команда обычной остановки/обновления.
Сначала сделайте backup, если данные нужны. Не восстанавливайте volumes рабочего облака в demo.

## Проверки без кластера

```text
kubectl kustomize deploy/k8s/base
kubectl kustomize deploy/k8s/demo
python -m pip install -r deploy/k8s/tests/requirements.txt
python -m unittest discover -s deploy/k8s/tests -v
python deploy/k8s/tests/validate.py --schema-dir .local/k8s-schemas --download
```

Последняя команда скачивает только публичные strict JSON schemas Kubernetes v1.35 и проверяет каждый отрендеренный ресурс; после первого запуска можно убрать `--download` для offline-проверки.
CI выполняет render/contracts/schema checks без запуска кластера. Это не доказательство успешного rollout или доставки события.
Фактические результаты текущей реализации и ограничения окружения записаны в [VALIDATION.md](VALIDATION.md).

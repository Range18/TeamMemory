# Матрица сценариев Analytics

Номера соответствуют [задаче](../../docs/tasks/task_analytics_context_and_delivery_scenarios.md). Для каждой строки указана автоматическая проверка и результат на CI run [47823701205](https://github.com/Range18/TeamMemory/actions/runs/47823701205), commit `8a1ded8`, 2026-12-07. Локальный Windows-прогон не выполнялся из-за Application Control; результаты подтверждены CI, а не локальным запуском.

| № | Сценарий | Проверка | Результат |
| --- | --- | --- | --- |
| 1 | Idle-порог | `Program.CheckBatchingAndApplication`: время получения сдвигается за idle-порог | PASS (CI 47823701205) |
| 2 | Максимальное ожидание при активной переписке | `Program.CheckBatchingAndApplication`: старое и новое сообщения, max-wait | PASS (CI 47823701205) |
| 3 | Лимит сообщений и остаток | `DeliveryScenarioChecks.CheckContextSelection`: 4 сообщения, лимит 3, оставшееся событие сохраняется | PASS (CI 47823701205) |
| 4 | Сообщение во время LLM | `DeliveryScenarioChecks.CheckInFlightArrival`: доставка в callback анализатора, проверка неизменного входа | PASS (CI 47823701205) |
| 5 | Reply внутри батча | `ReplyContextChecks`: два новых сообщения, без контекстного дубликата | PASS (CI 47823701205) |
| 6 | Reply на старый батч | `Program.CheckReplyBatches`: старый батч остаётся applied, исходное сообщение не переносится | PASS (CI 47823701205) |
| 7 | Продолжение без reply | `DeliveryScenarioChecks.CheckContextAndRevisions`, `ContextScenarioChecks`: история, последние сообщения и обновление задачи | PASS (CI 47823701205) |
| 8 | Ответ другого участника | `Program.CheckReplyBatches`, `ContextScenarioChecks`: задача другого автора, сохранение исполнителя | PASS (CI 47823701205) |
| 9 | Несколько ответов, цепочки и циклы | `ReplyContextChecks`, `DeliveryScenarioChecks.CheckContextSelection`: дедупликация, цепочка из 3 звеньев с циклом | PASS (CI 47823701205) |
| 10 | Исходного сообщения нет в inbox | `Program.CheckReplyBatches`, `ReplyContextChecks`: запасной снимок после хранения | PASS (CI 47823701205) |
| 11 | Нет текста или исходного сообщения | `ReplyContextChecks`: unavailable, анонимный/нетекстовый снимок | PASS (CI 47823701205) |
| 12 | Повтор EventId | `Program.CheckDeduplication`: шесть параллельных доставок | PASS (CI 47823701205) |
| 13 | Новое EventId того же сообщения | `Program.CheckDeduplication`, `DeliveryScenarioChecks.CheckEdits`: создание и отдельная ревизия | PASS (CI 47823701205) |
| 14 | Одинаковые ID разных источников/чатов | `ReplyContextChecks`, `Program.CheckBatchingAndApplication`: изоляция источников/чатов/команд/тем | PASS (CI 47823701205) |
| 15 | Неупорядоченная доставка, одинаковые timestamps | `DeliveryScenarioChecks.CheckContextSelection`: порядок по времени/MessageId и исключение будущего контекста | PASS (CI 47823701205) |
| 16 | Позднее старое сообщение | `DeliveryScenarioChecks.CheckContextAndRevisions`: review вместо отката состояния | PASS (CI 47823701205) |
| 17 | Неверное будущее время | `DeliveryScenarioChecks.CheckEdits`: source_clock_in_future; старое время — сценарий 16 | PASS (CI 47823701205) |
| 18 | Тайм-аут, отмена, HTTP 429/5xx | `LlmApiChecks`, `DeliveryScenarioChecks.CheckWorkerFailures`: HTTP-ошибки, тайм-аут, Retry-After | PASS (CI 47823701205) |
| 19 | Неверная авторизация/конфигурация LLM | `ContextScenarioChecks`, `DeliveryScenarioChecks.CheckWorkerFailures`: 401 без повторной горячей петли | PASS (CI 47823701205) |
| 20 | Невалидный/обрезанный/неоднозначный ответ | `LlmApiChecks`, `TaskChangeApplierChecks`, `ContextScenarioChecks`: JSON, finish_reason, уверенность, отсутствие частичного применения | PASS (CI 47823701205) |
| 21 | Сбой до фиксации inbox / публикации | `DeliveryScenarioChecks.CheckCrashBoundaries`, `TelegramDeliveryChecks`, `RabbitDeliveryChecks`: rollback, ожидание publish, ошибка не подтверждается как успех | PASS (CI 47823701205) |
| 22 | Inbox сохранён, подтверждение потеряно | `DeliveryScenarioChecks.CheckCrashBoundaries`, `RabbitDeliveryChecks`: сбой после commit и redelivery без ack | PASS (CI 47823701205) |
| 23 | Сбой формирования батча | `DeliveryScenarioChecks.CheckCrashBoundaries`: ошибка после SaveChanges до commit, отсутствие привязки | PASS (CI 47823701205) |
| 24 | Сбой до сохранения ответа модели | `DeliveryScenarioChecks.CheckModelRecovery("model_before_save")`: повтор внешнего вызова допустим | PASS (CI 47823701205) |
| 25 | Ответ сохранён, применение ещё не произошло | `DeliveryScenarioChecks.CheckModelRecovery("model_after_save")`: повтор без нового вызова модели | PASS (CI 47823701205) |
| 26 | Сбой применения задач | `DeliveryScenarioChecks.CheckCrashBoundaries`, `Program.CheckVersionConflict`: rollback и восстановление после commit | PASS (CI 47823701205) |
| 27 | Применено, но не опубликовано | `Program.CheckBatchingAndApplication`, `Program.CheckOutboxDelivery`: pending outbox и последующая публикация | PASS (CI 47823701205) |
| 28 | Публикация произошла, отметка потеряна | `RecoveryAndGitChecks.CheckOutboxRestart`, `PersistenceCompatibilityChecks.CheckDashboard`: повтор с тем же EventId, одна запись и уведомление | PASS (CI 47823701205) |
| 29 | Повтор первого батча отложен | `DeliveryScenarioChecks.CheckQueueOrder`: следующий того же ключа ждёт, другой ключ доступен | PASS (CI 47823701205) |
| 30 | Версия задачи изменилась во время анализа | `Program.CheckVersionConflict`, `DeliveryScenarioChecks.CheckContextAndRevisions`, `Program.CheckRisk`: конфликт, новая ревизия, сохранение предыдущего результата | PASS (CI 47823701205) |
| 31 | Лимит попыток, review и решение оператора | `DeliveryScenarioChecks.CheckWorkerFailures`, `CheckQueueOrder`, `CheckContextAndRevisions`: failed, лимит ревизий, skip/correct с аудитом | PASS (CI 47823701205) |
| 32 | Несколько реплик и освобождение блокировок | `Program.CheckLocks`, `CheckDeduplication`, `DeliveryScenarioChecks.CheckCrashBoundaries`: исключение работника/издателя, освобождение, идемпотентность | PASS (CI 47823701205) |
| 33 | Редактирование до обработки оригинала | `DeliveryScenarioChecks.CheckEdits`: edit до create, в анализе актуальный текст | PASS (CI 47823701205) |
| 34 | Редактирование после применения | `DeliveryScenarioChecks.CheckEdits`: отдельная ревизия и review; исправление результата — `CheckContextAndRevisions` | PASS (CI 47823701205) |
| 35 | Старое редактирование после нового | `DeliveryScenarioChecks.CheckEdits`: разные UpdateId одной секунды, старая версия superseded | PASS (CI 47823701205) |
| 36 | Старые данные/снимки после рестарта | `ReplyContextChecks`, `PersistenceCompatibilityChecks.CheckUpgrade`, `Program.CheckReplyBatches`: старый JSON, реальное дополнение старой схемы, восстановление входа | PASS (CI 47823701205) |
| 37 | Имена и внешние ссылки | `ContextScenarioChecks`, `RecoveryAndGitChecks`: делегирование, неоднозначное имя, Git namespace и запрет автозавершения | PASS (CI 47823701205) |
| 38 | Превышение бюджета | `ContextScenarioChecks`: сокращение с отметкой, обязательный контекст не обрезается, review при нехватке бюджета | PASS (CI 47823701205) |

Итог: 38/38 PASS в CI run 47823701205; 0 fail.

После этого run в рабочем дереве внесены уточнения по сценариям 7–11 и 38: контекст, связанный с задачей через историю, получает причину `history`; снимок заполняет отсутствующие поля сохранённого reply-сообщения; лимиты reply-контекста отмечаются в `truncations`; диагностические логи содержат первый EventId, ревизию и попытку. На изменённом дереве локально прошли `dotnet build` и `--analysis-only`; полный PostgreSQL/RabbitMQ прогон для этих уточнений не выполнялся и ожидает следующего CI.

Ограничения, которые не входят в автоматический PASS:

- Сценарии 5–11 и 18–20 проверены на детерминированном stub LLM; понимание естественного языка реальной моделью не проверялось.
- Сценарии 21–28 проверены на изолированных PostgreSQL/RabbitMQ; production-инфраструктура не использовалась.
- Сценарий 32 проверяет блокировку и повторную доставку, но не реальный кластер из нескольких worker-реплик; в текущей реализации работник анализа один.
- Сценарий 37 использует синтетические Git-события; реальный Git-коннектор не подключался.
- Реальный Telegram webhook, реальный LLM и ручной E2E не выполнялись.
- Telegram передаёт время редактирования с секундной точностью; две правки в одну секунду различаются только `SourceUpdateId`.

Названия локальных функций приведены с именем содержащего класса/файла. Чистые проверки и HTTP-заглушки не подтверждают понимание естественного языка реальной моделью: они проверяют состав контекста и применение детерминированных ответов. RabbitMQ-проверка воспроизводит publisher confirms, потерю ack при закрытии соединения и повторную доставку на настоящем брокере; идемпотентность бизнес-изменений проверяется отдельно на PostgreSQL.

```powershell
dotnet build TeamMemory.sln
dotnet run --project tests/AnalyticsService.Checks -- --analysis-only
docker compose -f tests/AnalyticsService.Checks/docker-compose.yml up -d postgres rabbitmq
dotnet run --project tests/AnalyticsService.Checks
dotnet run --project tests/AnalyticsService.Checks -- --rabbit-only
```

Тестовые подключения описаны в [README](README.md). При прерывании процесса могут остаться только отдельно именованные тестовые БД/очереди. Не направлять эти проверки на рабочую инфраструктуру.

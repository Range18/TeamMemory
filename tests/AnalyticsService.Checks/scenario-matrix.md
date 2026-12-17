# Матрица сценариев Analytics

Дополнение от 8 декабря 2026 года: `SignalPersistenceChecks` проверяет сохранение review вместе с независимыми изменениями, продолжение очереди, смысловой риск без оценки времени, отсутствие повторного применения, аудит исправления и запрет повторного LLM-анализа подтверждённой коррекции. Проверка включена в PostgreSQL-прогон; локально она не выполнялась из-за недоступного Docker daemon. Новые автономные тесты `SignalSensitivityTests`/`AnalysisEvaluationTests` проверяют группировку зависимостей, отложенные кандидаты, подбор задач, риски, оценочные метрики и разметку синтетических примеров. Инструкция запуска реальной LLM — в [руководстве по сигналам](../../docs/analytics-signal-sensitivity.md#оценка-качества).

Номера соответствуют [задаче](../../docs/tasks/task_analytics_context_and_delivery_scenarios.md). Для каждой строки ниже указана автоматическая проверка. Наличие проверки не означает результат PASS.

На предыдущем этапе локальная сборка решения и проекта проверок проходила; на ветке `context-refactor` она не перепроверялась. Локальный запуск в Windows не подтверждён: Windows Application Control блокирует исполняемый файл проверок; Docker daemon в этой среде недоступен. Строки ниже описывают проверки, а не результат PASS.

Фактическое доказательство: CI run [47696590829](https://github.com/Range18/TeamMemory/actions/runs/47696590829) завершён успешно 2026-12-06 на commit `aa1dcc1`. Job `backend` выполнил `dotnet build`, `--analysis-only`, полный прогон `AnalyticsService.Checks` с PostgreSQL и `--rabbit-only`; job `docker` собрал четыре образа. Это подтверждает выполнение в CI на указанном commit, но не локальный прогон и не сценарии с реальными Telegram/LLM. На ветке `context-refactor` повторный прогон не выполнялся, поэтому отдельные строки не переводятся в PASS автоматически.

| № | Сценарий | Проверка |
| --- | --- | --- |
| 1 | Idle-порог | `Program.CheckBatchingAndApplication`: время получения сдвигается за idle-порог |
| 2 | Максимальное ожидание при активной переписке | `Program.CheckBatchingAndApplication`: старое и новое сообщения, max-wait |
| 3 | Лимит сообщений и остаток | `DeliveryScenarioChecks.CheckContextSelection`: 4 сообщения, лимит 3, оставшееся событие сохраняется |
| 4 | Сообщение во время LLM | `DeliveryScenarioChecks.CheckInFlightArrival`: доставка в callback анализатора, проверка неизменного входа |
| 5 | Reply внутри батча | `ReplyContextChecks`: два новых сообщения, без контекстного дубликата |
| 6 | Reply на старый батч | `Program.CheckReplyBatches`: старый батч остаётся applied, исходное сообщение не переносится |
| 7 | Продолжение без reply | `DeliveryScenarioChecks.CheckContextAndRevisions`, `ContextScenarioChecks`: история, последние сообщения и обновление задачи |
| 8 | Ответ другого участника | `Program.CheckReplyBatches`, `ContextScenarioChecks`: задача другого автора, сохранение исполнителя |
| 9 | Несколько ответов, цепочки и циклы | `ReplyContextChecks`, `DeliveryScenarioChecks.CheckContextSelection`: дедупликация, цепочка из 3 звеньев с циклом |
| 10 | Исходного сообщения нет в inbox | `Program.CheckReplyBatches`, `ReplyContextChecks`: запасной снимок после хранения |
| 11 | Нет текста или исходного сообщения | `ReplyContextChecks`: unavailable, анонимный/нетекстовый снимок |
| 12 | Повтор EventId | `Program.CheckDeduplication`: шесть параллельных доставок |
| 13 | Новое EventId того же сообщения | `Program.CheckDeduplication`, `DeliveryScenarioChecks.CheckEdits`: создание и отдельная ревизия |
| 14 | Одинаковые ID разных источников/чатов | `ReplyContextChecks`, `Program.CheckBatchingAndApplication`: изоляция источников/чатов/команд/тем |
| 15 | Неупорядоченная доставка, одинаковые timestamps | `DeliveryScenarioChecks.CheckContextSelection`: порядок по времени/MessageId и исключение будущего контекста |
| 16 | Позднее старое сообщение | `DeliveryScenarioChecks.CheckContextAndRevisions`: review вместо отката состояния |
| 17 | Неверное будущее время | `DeliveryScenarioChecks.CheckEdits`: source_clock_in_future; старое время — сценарий 16 |
| 18 | Тайм-аут, отмена, HTTP 429/5xx | `LlmApiChecks`, `DeliveryScenarioChecks.CheckWorkerFailures`: HTTP-ошибки, тайм-аут, Retry-After |
| 19 | Неверная авторизация/конфигурация LLM | `ContextScenarioChecks`, `DeliveryScenarioChecks.CheckWorkerFailures`: 401 без повторной горячей петли |
| 20 | Невалидный/обрезанный/неоднозначный ответ | `LlmApiChecks`, `TaskChangeApplierChecks`, `ContextScenarioChecks`: JSON, finish_reason, уверенность, отсутствие частичного применения |
| 21 | Сбой до фиксации inbox / публикации | `DeliveryScenarioChecks.CheckCrashBoundaries`, `TelegramDeliveryChecks`, `RabbitDeliveryChecks`: rollback, ожидание publish, ошибка не подтверждается как успех |
| 22 | Inbox сохранён, подтверждение потеряно | `DeliveryScenarioChecks.CheckCrashBoundaries`, `RabbitDeliveryChecks`: сбой после commit и redelivery без ack |
| 23 | Сбой формирования батча | `DeliveryScenarioChecks.CheckCrashBoundaries`: ошибка после SaveChanges до commit, отсутствие привязки |
| 24 | Сбой до сохранения ответа модели | `DeliveryScenarioChecks.CheckModelRecovery("model_before_save")`: повтор внешнего вызова допустим |
| 25 | Ответ сохранён, применение ещё не произошло | `DeliveryScenarioChecks.CheckModelRecovery("model_after_save")`: повтор без нового вызова модели |
| 26 | Сбой применения задач | `DeliveryScenarioChecks.CheckCrashBoundaries`, `Program.CheckVersionConflict`: rollback и восстановление после commit |
| 27 | Применено, но не опубликовано | `Program.CheckBatchingAndApplication`, `Program.CheckOutboxDelivery`: pending outbox и последующая публикация |
| 28 | Публикация произошла, отметка потеряна | `RecoveryAndGitChecks.CheckOutboxRestart`, `PersistenceCompatibilityChecks.CheckDashboard`: повтор с тем же EventId, одна запись и уведомление |
| 29 | Повтор первого батча отложен | `DeliveryScenarioChecks.CheckQueueOrder`: следующий того же ключа ждёт, другой ключ доступен |
| 30 | Версия задачи изменилась во время анализа | `Program.CheckVersionConflict`, `DeliveryScenarioChecks.CheckContextAndRevisions`, `Program.CheckRisk`: конфликт, новая ревизия, сохранение предыдущего результата |
| 31 | Лимит попыток, review и решение оператора | `DeliveryScenarioChecks.CheckWorkerFailures`, `CheckQueueOrder`, `CheckContextAndRevisions`: failed, лимит ревизий, skip/correct с аудитом |
| 32 | Несколько реплик и освобождение блокировок | `Program.CheckLocks`, `CheckDeduplication`, `DeliveryScenarioChecks.CheckCrashBoundaries`: исключение работника/издателя, освобождение, идемпотентность |
| 33 | Редактирование до обработки оригинала | `DeliveryScenarioChecks.CheckEdits`: edit до create, в анализе актуальный текст |
| 34 | Редактирование после применения | `DeliveryScenarioChecks.CheckEdits`: отдельная ревизия и review; исправление результата — `CheckContextAndRevisions` |
| 35 | Старое редактирование после нового | `DeliveryScenarioChecks.CheckEdits`: разные UpdateId одной секунды, старая версия superseded |
| 36 | Старые данные/снимки после рестарта | `ReplyContextChecks`, `PersistenceCompatibilityChecks.CheckUpgrade`, `Program.CheckReplyBatches`: старый JSON, реальное дополнение старой схемы, восстановление входа |
| 37 | Имена и внешние ссылки | `ContextScenarioChecks`, `RecoveryAndGitChecks`: делегирование, неоднозначное имя, Git namespace и запрет автозавершения |
| 38 | Превышение бюджета | `ContextScenarioChecks`: сокращение с отметкой, обязательный контекст не обрезается, review при нехватке бюджета |

Названия локальных функций приведены с именем содержащего класса/файла. Чистые проверки и HTTP-заглушки не подтверждают понимание естественного языка реальной моделью: они проверяют состав контекста и применение детерминированных ответов. RabbitMQ-проверка воспроизводит publisher confirms, потерю ack при закрытии соединения и повторную доставку на настоящем брокере; идемпотентность бизнес-изменений проверяется отдельно на PostgreSQL.

```powershell
dotnet build TeamMemory.sln
dotnet run --project tests/AnalyticsService.Checks -- --analysis-only
docker compose -f tests/AnalyticsService.Checks/docker-compose.yml up -d postgres rabbitmq
dotnet run --project tests/AnalyticsService.Checks
dotnet run --project tests/AnalyticsService.Checks -- --rabbit-only
```

Тестовые подключения описаны в [README](README.md). При прерывании процесса могут остаться только отдельно именованные тестовые БД/очереди. Не направлять эти проверки на рабочую инфраструктуру.

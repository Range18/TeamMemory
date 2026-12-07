# Unit-покрытие бизнес-логики

Задача: [#13](https://github.com/Range18/TeamMemory/issues/13). Контур запускает
unit-тесты без PostgreSQL, RabbitMQ и внешнего LLM и требует строго больше 60%
line coverage для выбранной бизнес-логики. Ровно 60.00% считается падением.

## Команда

Из корня репозитория:

```powershell
python tests/coverage/run_unit_coverage.py
```

Скрипт сам делает `dotnet tool restore`, запускает
`tests/TeamMemory.UnitTests`, собирает Cobertura, строит HTML и проверяет порог.
Нужны только .NET SDK 10 и Python 3; база, брокер и LLM не используются.

## Что входит в покрытие

Покрытие ограничено классами с бизнес-правилами, а не всем приложением:

| Сборка | Классы | Что проверяется |
| --- | --- | --- |
| `AnalyticsService` | `TaskChangeApplier` | применение изменений задач, версии, история, события, отказы |
| `AnalyticsService` | `ReplyContextBuilder` | reply-контекст, fallback на снимок, границы и лимиты |
| `AnalyticsService` | `ContextBudget` | порядок обрезки контекста и обязательный минимум |
| `AnalyticsService` | `ExternalReferences` | ссылки GitHub/GitLab и номера задач |
| `AnalyticsService` | `AnalyticsOptions`, `LlmApiOptions`, `TelegramMessageDto`, `NotDefaultAttribute` | валидация настроек и входных данных |
| `DashboardService` | `GroupAccessPolicy` | доступ менеджера к группам и получатели уведомлений |
| `DashboardService` | `DigestFormatter`, `GroupDigestService` | форматирование и правила дайджеста, доступ к группе |
| `IngestionService` | `TelegramEventMapper`, `TelegramReplyMapper` | стабильные EventId, создание/редактирование, chat_shared, reply |
| `Shared.Web` | `TelegramInitDataValidator` | HMAC, auth_date, user и границы initData |

## Что исключено и почему

Исключены только generated/infrastructure-слои, а не непокрытые бизнес-классы:

- `Program.cs`, DI/configuration — composition root;
- `Infrastructure/**`, `Data/**`, `Entities/**`, `*DbContext`, `AnalyticsStore*`,
  `SchemaUpgrade`, `DatabaseSessionLock`, `OutboxPublisher` — PostgreSQL-инфраструктура,
  проверяется существующими integration checks;
- `Consumers/**`, Workers, `Hubs`, `Controllers`, `TasksApi` — транспорт, HTTP и
  фоновые процессы;
- `HttpMessageBatchAnalyzer` и `Contracts/Llm/**` — адаптер внешнего LLM,
  отдельно проверяется `--llm-api-only` с подменным HTTP;
- `Shared.Observability/**`, `HttpErrors`, `TelegramMiniAppAuthenticationHandler` —
  телеметрия и ASP.NET middleware;
- `**/obj/**` и сгенерированные regex-методы.

## Порог и проверка границы

`tests/coverage/check_coverage.py` считает покрытие по фактическим `<line hits>`
в Cobertura и падает при `<= 60.00%`. Граница проверяется self-tests:

```powershell
python -m unittest discover -s tests/coverage -p "test_*.py" -v
```

- 60.00% → exit 1;
- 60.01% → exit 0;
- пустой отчёт → ошибка, а не 100%.

Эти же self-tests запускаются в CI до основного прогона.

## Артефакты CI

Job `unit-coverage` в `.github/workflows/ci.yml` публикует:

- `unit-test-results` — TRX и сырой Cobertura от `dotnet test`;
- `unit-coverage` — merged Cobertura, HTML, текстовый summary и
  `summary.txt` с процентом и списком классов.

`ci-ok` зависит от `unit_coverage`, поэтому нарушение порога блокирует merge.

## Фактический прогон

Локальный прогон 7 декабря 2026 на ветке `ci-check`, коммит `f2a05fb`:

- `41` тест пройден, `0` failed, `0` skipped;
- line coverage `98.85%` (`431/436` строк);
- порог `> 60.00%` пройден;
- self-tests границы: `60.00%` → exit 1, `60.01%` → exit 0.

Отчёт содержит только классы с исполняемыми sequence points. `LlmApiOptions`
проверяется тестами, но его логика находится в iterator state machine и не даёт
отдельных строк в Cobertura; поэтому в списке ниже его нет.

Фактический список из merged Cobertura:

```text
100.00%  AnalyticsService.Analysis.AnalyticsOptions (4/4)
100.00%  AnalyticsService.Analysis.ContextBudget (25/25)
100.00%  AnalyticsService.Analysis.ExternalReferences (2/2)
100.00%  AnalyticsService.Analysis.ReplyContextBuilder (30/30)
 97.88%  AnalyticsService.Analysis.TaskChangeApplier (185/189)
100.00%  AnalyticsService.Contracts.TelegramMessageDto (19/19)
100.00%  AnalyticsService.Validation.NotDefaultAttribute (2/2)
100.00%  GroupDashboard.Api.Auth.GroupAccessPolicy (5/5)
100.00%  GroupDashboard.Api.Services.DigestFormatter (32/32)
100.00%  GroupDashboard.Api.Services.GroupDigestService (2/2)
100.00%  IngestionService.Contracts.TelegramEventMapper (68/68)
100.00%  IngestionService.Contracts.TelegramReplyMapper (10/10)
 97.92%  Shared.Web.Authentication.TelegramInitDataValidator (47/48)
```

Наличие тестов и зелёный локальный прогон не означают успешный CI run: результат
конкретного workflow смотрится в GitHub Actions и здесь не подменяется.

## Соответствие старым проверкам

Полезные unit-сценарии из консольного набора перенесены без удаления integration
checks:

| Старая проверка | Новый xUnit-класс |
| --- | --- |
| `TaskChangeApplierChecks` | `TaskChangeApplierTests` |
| `ValidationChecks` | `ValidationTests` |
| `ReplyContextChecks` | `ReplyContextBuilderTests` |
| unit-части `ContextScenarioChecks` | `TaskChangeApplierTests`, `ContextBudgetTests`, `ExternalReferencesTests` |
| `GroupMappingChecks` | `TelegramMappingTests` |

`tests/AnalyticsService.Checks` по-прежнему запускается в job `backend` со всеми
PostgreSQL/RabbitMQ проверками.

# Метаграфовое хранилище и среда агентов

Рабочий прототип на C# и .NET 10. Хранилище записывает изменения метаграфа в PostgreSQL, а фоновая служба выполняет продукционные правила в ответ на эти изменения.

## Текущее состояние

- **Хранилище** применяет `ChangeSet` атомарно через единственного писателя, поддерживает повторную отправку по `changeset_id` и чтение снимка по номеру транзакции или времени. События об изменениях записываются в `outbox`.
- **Среда агентов** загружает граф в рабочую память и обновляет её по событиям из `outbox`. Движок пересчитывает затронутые совпадения и выполняет по одной активации за цикл. Поддерживаются области видимости агентов, приоритеты правил, отрицательные условия (`not`), защита от повторного срабатывания на том же совпадении и ограничение глубины каскада.
- **Агенты и правила** создаются из JSON и хранятся в метаграфе. Правила можно добавлять во время работы службы. Структура альфа-сети также представлена фрагментом метаграфа.

Прототип работает напрямую с PostgreSQL. REST API, адаптер центрального хранилища и согласование изменений через proposals пока не реализованы. Уведомления в демонстрации создаются как элементы метаграфа. Для сопоставления правил служба держит весь граф в памяти процесса.

## Структура репозитория

| Раздел | Содержимое |
| --- | --- |
| [MetagraphStorage.slnx](files/code/metagraph-storage/MetagraphStorage.slnx) | Решение .NET |
| [MetagraphStorage.Core](files/code/metagraph-storage/src/MetagraphStorage.Core) | Хранилище, чтение снимков, запись `ChangeSet` и миграции PostgreSQL |
| [MetagraphAgents.Core](files/code/metagraph-storage/src/MetagraphAgents.Core) | Движок правил, каталог агентов и фоновая служба `AgentHost` |
| [MetagraphStorage.Tests](files/code/metagraph-storage/tests/MetagraphStorage.Tests) | Интеграционные тесты xUnit на PostgreSQL, включая сравнение результатов движка с полным перебором |
| [Демонстрация](files/code/metagraph-storage/examples/MetagraphStorage.Demo) | Запуск фоновой службы и демонстрационных сценариев |
| [Примеры правил](files/code/metagraph-storage/examples/agents) | Проверка заполненности, поиск пересекающихся назначений, уведомления, карточки студентов и остановка каскада |

## Запуск

Понадобятся .NET SDK 10 и PostgreSQL 16 или новее. Команды ниже выполняются в PowerShell из корня репозитория. Создайте две отдельные пустые базы в кодировке UTF‑8, например `mgdemo` для демо и `mgtest` для тестов. Строки подключения должны соответствовать вашему экземпляру PostgreSQL. Схему создают миграции при запуске.

### Демо

```powershell
$env:MG_CONNECTION = 'Host=localhost;Username=postgres;Database=mgdemo'
dotnet run --project ./files/code/metagraph-storage/examples/MetagraphStorage.Demo/MetagraphStorage.Demo.csproj -- --no-measure
```

Уберите `-- --no-measure`, чтобы включить замер с 1000 сгенерированных правил. [Сохранённый вывод демо](files/code/metagraph-storage/examples/demo-output.txt) показывает результаты предыдущего запуска.

### Тесты

```powershell
$env:MG_TEST_CONNECTION = 'Host=localhost;Username=postgres;Database=mgtest'
dotnet test ./files/code/metagraph-storage/MetagraphStorage.slnx
```

Используйте одноразовую базу для тестов. Тесты очищают таблицы между сценариями.

Подробности реализации описаны в [README исходников](files/code/metagraph-storage/README.md) и [архитектуре v2](files/architecture/metagraph_storage_architecture_v2.md). Условия использования проекта приведены в [LICENSE](LICENSE).

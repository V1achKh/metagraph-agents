# Исходники метаграфового хранилища и среды агентов

Команды сборки, запуска демо и тестов приведены в [README репозитория](../../../README.md). В [архитектуре](../../architecture/metagraph_storage_architecture_v2.md) описаны модель хранения, обработка событий и цикл исполнения правил.

| Проект | Назначение |
| --- | --- |
| [MetagraphStorage.Core](src/MetagraphStorage.Core) | Миграции PostgreSQL, операции изменения графа, чтение снимков и журнала событий |
| [MetagraphAgents.Core](src/MetagraphAgents.Core) | Каталог агентов, сопоставление шаблонов, исполнение правил и фоновая служба |
| [MetagraphStorage.Demo](examples/MetagraphStorage.Demo) | Консольная программа, которая создаёт пример графа и запускает агентов |
| [MetagraphStorage.CentralApi](examples/MetagraphStorage.CentralApi/README.md) | Консольный режим чтения центрального API и подготовки предложения по совпадению |
| [MetagraphStorage.Tests](tests/MetagraphStorage.Tests) | Тесты хранилища, среды агентов и демонстрационных правил на PostgreSQL |

## Правило для произвольных типов

Этот шаблон находит направленное ребро с атрибутом `label = "connects"` между элементами типов `InputA` и `InputB`. Правило создаёт `Result`, копирует `name` из обеих вершин и связывает результат с ними. Блок `not` запрещает создание результата, если такой элемент уже связан с этой парой. При отсутствии `scope` агент работает по всему графу.

```json
{
  "name": "Сборка результата",
  "rules": [
    {
      "name": "Создать результат для пары",
      "pattern": {
        "nodes": [
          { "var": "?a", "type_name": "InputA", "where": [["name", "exists"]] },
          { "var": "?b", "type_name": "InputB", "where": [["name", "exists"]] }
        ],
        "links": [
          { "kind": "edge", "from": "?a", "to": "?b", "where": [["label", "=", "connects"]] }
        ],
        "not": [
          {
            "nodes": [{ "var": "?r", "type_name": "Result" }],
            "links": [
              { "kind": "edge", "from": "?r", "to": "?a" },
              { "kind": "edge", "from": "?r", "to": "?b" }
            ]
          }
        ]
      },
      "ops": [
        {
          "op": "create_element",
          "type_name": "Result",
          "as": "?result",
          "attrs": { "left": "?a.name", "right": "?b.name" }
        },
        { "op": "create_edge", "from": "?result", "to": "?a" },
        { "op": "create_edge", "from": "?result", "to": "?b" }
      ]
    }
  ]
}
```

Вызов `AgentCatalog.CreateAgentAsync(writer, json)` сохраняет описание в метаграфе. Элементы `InputA` и `InputB` создаются через `CreateElement`: передайте тип в `SystemAttrs["type_name"]`, а `name` в `Attrs`. Ребро создаётся через `CreateEdge`. В [Program.cs](examples/MetagraphStorage.Demo/Program.cs) показано, как запустить писателя и фоновую службу, зарегистрировать JSON-агентов и записывать элементы через `ChangeSet`. Консольное демо загружает свои сценарии из следующей таблицы.

| Правило | Сценарий |
| --- | --- |
| [completeness.json](examples/agents/completeness.json) | Создаёт замечание при отсутствии контакта и снимает его после заполнения поля |
| [conflicts.json](examples/agents/conflicts.json) | Записывает конфликт при пересечении назначений одного преподавателя |
| [notifications.json](examples/agents/notifications.json) | Создаёт элемент «Уведомление» по замечанию или конфликту |
| [cards.json](examples/agents/cards.json) | Создаёт карточку по данным студента и группы |
| [cascade.json](examples/agents/cascade.json) | Переключает состояние лампы двумя правилами до достижения предела каскада |

В [demo-output.txt](examples/demo-output.txt) сохранён вывод одного из запусков. В сценарии с лампой статус `Failed` и причина `cascade_depth 11 > 10` показывают, что защита остановила каскад. Замер в конце вывода относится к сопоставлению правил на сгенерированных данных.

Флаг `--trace-card` запускает отдельный сценарий с тем же [правилом карточки](examples/agents/cards.json). Он выводит номер пакета с двумя связями, оба совпадения в очереди, номер записи карточки и снятое совпадение. В конце сценарий проверяет число карточек в базе и отсутствие ожидающих действий. [Команда запуска](../../../README.md#локальный-запуск).

## Сравнение сопоставления

[Замер в памяти](examples/MetagraphStorage.Demo/MatchingComparison.cs) сравнивает инкрементальное обновление совпадений с полным поиском. Полный поиск использует те же альфа-индексы и алгоритм сопоставления, но после каждого изменения заново строит множество совпадений. В обеих нагрузках по 1000 правил.

| Нагрузка | Правила и изменения |
| --- | --- |
| `distributed` | Правила на одну вершину распределены по 50 типам и четырём атрибутам. Изменение одного атрибута пересекает два порога. |
| `shared_type_edges` | Двенадцать вершин одного типа связаны рёбрами с общей вершиной. Все правила используют одну форму связанного шаблона, но разные пороги. Изменение оценки пересекает 999 порогов. |

Запуск в PowerShell из корня репозитория без PostgreSQL.

```powershell
dotnet build ./files/code/metagraph-storage/examples/MetagraphStorage.Demo/MetagraphStorage.Demo.csproj -c Release
dotnet run --no-build -c Release --project ./files/code/metagraph-storage/examples/MetagraphStorage.Demo/MetagraphStorage.Demo.csproj -- --compare-matching
```

Для каждой нагрузки выполняются 30 шагов прогрева и 120 измеряемых изменений с фиксированным начальным значением генератора. Порядок запуска двух способов чередуется. После **каждого** шага программа сверяет ключи совпадений, а при расхождении прерывает прогон. CSV содержит p50 и p95 времени сопоставления, число проверенных шагов и среднее число правил, выбранных для обработки. Получение события, обновление графа в памяти, проверка равенства, PostgreSQL, HTTP и исполнение действий не входят в замер. Результаты относятся к двум указанным нагрузкам.

## Сравнение TREAT и Rete

Флаг `--compare-beta` запускает две инкрементальные сети. [RuleNetwork](src/MetagraphAgents.Core/Net/RuleNetwork.cs) ищет от изменившегося элемента по связям метаграфа. [BetaRuleNetwork](src/MetagraphAgents.Core/Net/BetaRuleNetwork.cs) хранит частичные совпадения и переиспользует общие начальные участки правил. [Стенд](examples/MetagraphStorage.Demo/BetaComparison.cs) подаёт обеим сетям одинаковые изменения и сверяет ключи активных, появившихся и снятых совпадений. [Отчёт по пяти нагрузкам](benchmarks/rete/README.md) содержит результаты, параметры измерения и CSV всех повторов.

Эксперимент можно запустить без PostgreSQL. Команды для PowerShell из корня репозитория:

```powershell
dotnet build ./files/code/metagraph-storage/MetagraphStorage.slnx -c Release
$demo = './files/code/metagraph-storage/examples/MetagraphStorage.Demo'
$env:DOTNET_TieredCompilation = '0'
dotnet run --project $demo -c Release --no-build -- --compare-beta
dotnet run --project $demo -c Release --no-build -- --beta-card
dotnet test ./files/code/metagraph-storage/tests/MetagraphStorage.Tests -c Release --no-build --filter "FullyQualifiedName~BetaNetworkTests|FullyQualifiedName~CorrelatedAbsenceTests"
```

Команда `--beta-card` подаёт события [правила карточки](examples/agents/cards.json) в память. Она показывает, как две группы дают два совпадения и как созданная карточка блокирует оба. Результат сверяется с основной сетью и независимым полным поиском. Для показа записи карточки в PostgreSQL используется `--trace-card`.

## Проверки

- [StorageTests.cs](tests/MetagraphStorage.Tests/StorageTests.cs) проверяет транзакции, повторную отправку пакетов, историю, предусловия и работу писателя.
- [AgentTests.cs](tests/MetagraphStorage.Tests/AgentTests.cs) и [ScopeAndAlphaTests.cs](tests/MetagraphStorage.Tests/ScopeAndAlphaTests.cs) проверяют исполнение правил, приоритеты, перезапуск, области агентов и проекцию альфа-сети.
- [DemoAgentsTests.cs](tests/MetagraphStorage.Tests/DemoAgentsTests.cs) запускает те же JSON-правила, что и демо.
- [NetworkEquivalenceTests.cs](tests/MetagraphStorage.Tests/NetworkEquivalenceTests.cs) сравнивает совпадения инкрементального движка с полным пересчётом после каждого пакета изменений.
- [RegressionTests.cs](tests/MetagraphStorage.Tests/RegressionTests.cs) покрывает очередь активаций, симметричные совпадения, большие пакеты событий и масштабирование сопоставления.
- [CentralApiTests.cs](tests/MetagraphStorage.Tests/CentralApiTests.cs) проверяет HTTP-запросы и запуск правил на подменном транспорте. Для этих тестов PostgreSQL и внешний сервер не требуются.

Тестовый процесс использует `MG_TEST_CONNECTION`. На Linux при отсутствии этой переменной [PostgresFixture](tests/MetagraphStorage.Tests/PostgresFixture.cs) пытается запустить временный кластер из установленного PostgreSQL в `/usr/lib/postgresql`. На Windows задайте строку подключения к отдельной пустой базе.

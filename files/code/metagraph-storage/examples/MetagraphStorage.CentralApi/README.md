# Подключение агента к центральному хранилищу

Консольная программа читает подграф центрального хранилища и передаёт его в сеть сопоставления правил. Агент берёт правила из JSON-файла. Для HTTP-режима нужен сервер Metagraph Central Storage API и .NET SDK 10.

## Подготовка тестовых данных

Команды выполняются в PowerShell из корня публикуемого репозитория. Подставьте адрес стенда. Пример использует типы `InputA`, `InputB` и `InputBundle`. Правила для них находятся в [central-result.json](../agents/central-result.json).

```powershell
$api = 'http://localhost:5080'
$project = './files/code/metagraph-storage/examples/MetagraphStorage.CentralApi/MetagraphStorage.CentralApi.csproj'
$rules = './files/code/metagraph-storage/examples/agents/central-result.json'
$endpoint = "$api/api/v1/elements"

$left = Invoke-RestMethod $endpoint -Method Post -ContentType 'application/json' -Body '{"type":"InputA","attributes":{"name":{"dataType":"string","value":"Left"}}}'
$right = Invoke-RestMethod $endpoint -Method Post -ContentType 'application/json' -Body '{"type":"InputB","attributes":{"name":{"dataType":"string","value":"Right"}}}'
$bundle = Invoke-RestMethod $endpoint -Method Post -ContentType 'application/json' -Body (@{ type = 'InputBundle'; children = @($left.id, $right.id) } | ConvertTo-Json)
```

Для наблюдения за появлением совпадения создайте `InputBundle` только с `$left.id`, запустите `watch` и добавьте второго ребёнка отдельным PATCH-запросом к `/api/v1/elements/{id}` с `addChildren`. В URL подставьте ID через `[Uri]::EscapeDataString($bundle.id)`.

## Запуск агентом

Обычный режим создаёт предложение по одному совпадению на текущей ревизии. Если совпадений несколько, выбирается первое по приоритету правила и порядку в JSON.

```powershell
dotnet run --project $project -- propose $api $bundle.id demo-agent $rules
# Вместо propose можно запустить watch и дождаться нового совпадения.
# Для подтверждения подставьте proposal.proposalId из вывода.
dotnet run --project $project -- approve $api '<proposal-id>' demo-reviewer
```

`Pending` означает, что предложение зарегистрировано. Результат подтверждения выводится отдельно. Для отклонения используется команда `reject` с теми же аргументами. При конфликте ревизии или сетевой ошибке программа возвращает ошибку, а отправка автоматически не повторяется.

Для автономного тестового сценария есть прямая команда. Она разрешает только создание одного элемента с атрибутами и уже существующими детьми, которое API принимает одним атомарным запросом. Запустите её на отдельном тестовом наборе, если предложение уже применено.

```powershell
dotnet run --project $project -- apply-create $api $bundle.id demo-agent $rules
# Подставьте element.id и element.revision из вывода команды.
dotnet run --project $project -- read $api '<element-id>' '<revision>'
```

Проверяемый результат — элемент типа `Result` с атрибутами `left = "Left"`, `right = "Right"` и двумя исходными вершинами в `children`. Перед прямой записью программа ещё раз проверяет текущую ревизию. Прямой вызов создания не принимает условие по ревизии, поэтому используется на тестовых данных без параллельной записи в сценарий.

## Границы HTTP-режима

- [HTTP-клиент](../../src/MetagraphAgents.Core/CentralApi/CentralApiClient.cs) запрашивает текущую ревизию и подграф на этой ревизии. Для `propose`, `watch` и `apply-create` можно добавить аргумент глубины от 1 до 10. У `watch` совпадения из первого снимка служат базой. Он опрашивает текущую ревизию и останавливается после первого предложения для вновь появившегося совпадения. Промежуточные состояния между двумя опросами могут быть пропущены.
- [Снимок](../../src/MetagraphAgents.Core/CentralApi/CentralGraphSnapshot.cs) передаёт в сеть вложенность `Contains`, типы и атрибуты элементов, а также направленные связи `Edge`. DTO связи не даёт её ID и атрибутов. Совпадающие пары концов с одинаковыми портами представляются одной связью. В HTTP-шаблонах фильтры по свойствам и прикладному типу ребра отклоняются. Отрицательные условия `not` проверяются в пределах загруженного подграфа.
- [Подготовка предложения](../../src/MetagraphAgents.Core/CentralApi/CentralProposalBuilder.cs) использует поля запросов создания элемента, изменения атрибутов и установки связи для полезной нагрузки операций `AgentProposal`. Схема API объявляет эту нагрузку открытым объектом. Конкретную обработку этих пакетов нужно подтвердить на сервере преподавателя.
- `include` с новым родителем и существующим ребёнком сворачивается в `CreateElement.children`. Другие ссылки на создаваемый элемент внутри пакета, рёбра с атрибутами и отключение или восстановление элемента отклоняются до первого запроса записи. Для JSON агента область задаётся HTTP-аргументом корня.
- HTTP-режим выполняет одну активацию за вызов. Состояние очереди между запусками команды не сохраняется. Локальная фоновая служба с инкрементальным сопоставлением и журналом запусков описана в [архитектуре](../../../../architecture/metagraph_storage_architecture_v2.md).

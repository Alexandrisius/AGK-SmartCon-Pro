namespace SmartCon.Core.Services.Agent;

public static partial class AgentToolPackSkills
{
    private static IEnumerable<(string Pack, string Markdown)> FamiliesSkills() =>
        new[] { ("families", Families) };

    private const string Families = @"## Пак families: семейства, типы и параметры

Правка идёт в отдельном документе семейства и возвращается в проект загрузкой.

### Уровень правки: сначала семейство
- Параметры заказчика (ФОП), формулы и таблицы поиска по умолчанию живут В СЕМЕЙСТВЕ
  (`add_family_parameter` → `set_family_formula`/`map_family_parameters`): переживают
  перезагрузку и новый типовой каталог, формулы продолжают считать.
- Проектные привязки (`add_project_shared_parameter`) — только по явному запросу: замораживают
  значения, выключают формулы; уровень всегда выбирает пользователь.
- **Модель vs аннотация**: «по всем семействам» = загружаемые МОДЕЛЬНЫЕ семейства модельных
  категорий (формируют модель и спецификации). Марки/аннотации/титульники — оформление
  без данных: только по явной просьбе, отдельным блоком, не в счётчике миграции.

### Карта тулов
- Чтение: `list_families`, `list_family_types`, `get_family_parameters`,
  `get_family_parameter_values` (один параметр: формула + значения),
  `find_families_with_parameter` (`includeInstanceParameters=true` — instance-параметры),
  `get_family_labels` (лейблы марок: sample text; связь лейбл→параметр до Revit 2027 НЕчитается
  API (CF-3799), перепривязка вручную в Family Editor; «марки живы» — TagText меток через
  get_element_details),
  `list_shared_parameters` (нужен активный ФОП; иначе `shared_parameter_file_missing` →
  `set_shared_parameter_file` пака params; чужой ФОП читается по `path` — как текст, активный
  не переключается: сравнение стандартов двумя вызовами).
- `category` (строка/массив, OST_*/имя/id), `summary`, `placedOnly`, `fields`/`parameterNames`.
  Системных семейств нет — их типы даёт `list_system_types`.
- Запись: `rename_family_parameter`, `add_family_parameter` (один параметр или `items[]` до 50 —
  одна транзакция и ОДНА перезагрузка), `set_family_parameter_values`, `set_family_formula`,
  `map_family_parameters`, `remove_family_parameter`, `replace_family_parameter`.
- Не общий параметр семейства не бывает полем спецификации (`field_not_available`).
- Типы и файлы: `duplicate_family_type`, `rename_family_type`, `replace_family_type` (bulk),
  `load_family` (.rfa), `purge_families` (destructive, confirmNames), `delete_family_types`.
- `blastRadius` в каждом write — показывайте радиус загрузки.
- Семейные джобы: в `select` категории — `categoryIds` ИЛИ `categoryNames`/`categories`
  (имя/OST_*/id). Аудит «что лежит в документах N семейств»: `get_family_parameters
  (familyIds[])` ≤50 за вызов + `parameterNamePrefix:""<префикс>""` + `compact:true`.

### Три уровня, которые нельзя путать
- **Семейство** (`familyId`/`familyName`) → **тип** (`FamilySymbol`: параметры типа) →
  **экземпляр** (`FamilyInstance`: `scope:instance`; `scope:type` — весь тип).

### Кухня Revit
- `Document.EditFamily` — копия без редактора; нельзя в транзакции, для системных/in-place
  и при открытом Family Editor.
- Документ семейства — отдельный `Document` (I-03b): транзакции на нём.
- Правится только `FamilyManager.CurrentType`; без типов значения задавать некуда.
- После правки семейство **перезагружается**: id/uniqueId меняются (`previousFamilyId`),
  адресуйте по `familyName`.
- Перезагрузка не переименовывает типы проекта: переименованный тип — дубль
  (`rename_family_type`; дубль удаляет `delete_family_types`).
- `Document.Delete(FamilySymbol)` удаляет тип **и все экземпляры** — это `force=true`.
- `duplicate_family_type` — независимая копия; `rename_family_type` не трогает экземпляры;
  `replace_family_type` — bulk одним `ChangeTypeId` (несовместимые — `type_not_valid_for_element`).
- `duplicate/rename/replace_family_type` работают и с **системными типами** (#441):
  `typeName + categoryName` или id из `list_system_types`.
- `load_family` — .rfa по пути: дубль имени → `family_already_loaded`; `overwrite=true` не
  откатывается.
- `purge_families`: кандидат — без размещённых экземпляров; in-place отдельно.
- `FamilyManager.Set` пишет во внутренних единицах; `SetValueString` парсит строку в единицах
  документа; `Set` отказывает под формулой.
- `FamilyParameter.Formula` — только чтение; `SetFormula` ставит/снимает; цикл — invalid formula.
- Диалект формул: имена регистрозависимы, `<=`/`>=` нет (`NOT(a > b)`), условие — `IF(cond, t, f)`,
  округление — `round/roundup/rounddown`; единицы только одинаковые.
- Добавление: обычный (`name` + `storageType`) и **shared** (по `guid`; `createDefinition=true`
  создаёт определение в ФОП); shared-определение фиксируется при загрузке.
- Built-in имена («Код по классификатору») отклоняются (`parameter_name_taken`).
- `createDefinition=true` пишет вне транзакции семейства: откат джобы ФОП не вернёт.
- `map_family_parameters`: source/target одного scope и размерности (`scope_mismatch`/
  `spec_mismatch`), без конверсии; `values` снимает формулу target; `createTarget:true` — цель из ФОП.
  Пустой источник — skip `sourceValueEmpty:true`.
- `rename_family_parameter` не переименовывает **shared** (`shared_parameter_not_renameable`; имя
  из определения); built-in не переименовываются и не удаляются.
- `remove_family_parameter` удаляет family и shared (по `guid`); built-in нельзя (`builtin_not_removable`).
- Перед правкой создаётся backup `.rfa`; `undo_last` восстанавливает семейство.

### Инварианты
- Все write-тулы: `dryRun=true`, затем apply; ошибка в документе семейства откатывает транзакцию
  (`transaction_rolled_back`).
- Единицы: length/angle/area/volume требуют `unit` (`unit_required`); `number` — без единицы;
  `text`/`yesno`/`integer`/`material` единицу не принимают.
- `parameter` ищется по имени в рамках `scope`; при неоднозначности — `guid` (имена экземплярного
  и типового могут совпадать).
- `set_family_parameter_values`: `typeId` — `FamilySymbol` **проекта**; `typeName` — тип
  документа семейства. Read-back тулов проверяет только типовые; instance — отдельно.
- `delete_family_types`, `remove/replace_family_parameter`, `purge_families` не откатываются
  (`undoSupported=false`; у первых трёх есть `backupPath`); `duplicate/rename/replace_family_type`
  и `load_family` (без overwrite) откатываются.
- Перед `delete_family_types` — `list_family_types(includePlaced=true)`: размещённые экземпляры
  это радиус поражения (`type_in_use` без `force=true`).
- После записи — read-back (`get_family_parameters(includeValues=true)`).

### Форма get_family_parameters
- Несколько семейств — один вызов `get_family_parameters(familyIds:[…])` (до 50, `families[]`); `parameterNamePrefix`+`compact` — аудит определений в 50 семействах за вызов.
- `parameters[]` — плоский массив: `id`, `name`, `scope`, `isShared`, `guid`, `storageType`,
  `formula`, `canSetValue`.
- `valuesByType[]` — `typeName`, `value` (внутренние единицы), `displayValue` (с единицей), `unit`,
  `hasValue`.
- `isShared`/`nestedFamilies[]`/`sharedNestedCount`: **общее вложенное** семейство идёт в
  спецификации отдельной строкой; геометрическое вложение — нет.
- Тул читает **документ семейства** (FamilyManager): Проектный общий параметр в ответе
  отсутствует — его читает `list_family_types(familyId, parameterNames, valueScope:type)`.
- Read-back параметра: `get_family_parameter_values` (формула + значения).
- Миграция ФОП: привязка проекта перекрывает scope/группу (`projectBinding`);
  instance-значения/пустые привязки — пак params. Instance-проверка —
  `list_family_types(valueScope:instance)`.
- **Scope в `find_families_with_parameter`**: `family+project` без проверки — ПРЕДПОЛОЖЕНИЕ
  по GUID-биндингу (непортированные выглядели портированными). `verifyFamilyScope:true`
  (умолчание) открывает документы семейств и понижает до `project`; пасс ограничен
  `verificationLimit=25` И `verificationSeconds=120`; при `truncated:true` —
  `verificationOffset=scopeVerification.nextVerificationOffset`. Миграция — по
  `parameterScope:""family+""` с верификацией.

### Рецепты
1. «Добавь общий параметр из ФОП»: `list_shared_parameters(nameContains:)` → если нет,
   `add_family_parameter(isShared:true, createDefinition:true)`; нет ФОП —
   `set_shared_parameter_file` (путь называет пользователь).
2. «Перенеси значения из A в B»: `get_family_parameters(includeValues=true)` →
   `map_family_parameters(mappings:[{source:{name:A}, target:{name:B}}], mode:""values"")`.
3. «Поставь формулу длины»: `set_family_formula(parameter:""Длина"", formula:""Ширина * 2"")`;
   константа без единиц = единицы параметра (длина: ""100"" = 30.5 м). Юнит-литерал в ВЫРАЖЕНИИ —
   стандартное снятие размерности (`Масса / 1 кг`); юнит-константа как ЗНАЧЕНИЕ отвергается —
   фикс через `set_family_parameter_values`.
4. «Убери лишний тип»: `list_family_types(includePlaced=true)` → `delete_family_types(dryRun=true)`
   → решение о `force` → apply.
5. «Независимый вариант типа»: `duplicate_family_type` → `set_family_parameter_values` на новый тип.
6. «Переведи все элементы на новый тип»: `duplicate_family_type` →
   `replace_family_type(fromTypeIds, targetTypeId)` — bulk одним вызовом.
7. «Загрузи семейство из файла»: `load_family(path, dryRun=true)` → apply; дубль имени — решить
   с пользователем (`overwrite=true` или отказаться).
8. «Почисти неиспользуемые семейства»: `purge_families(dryRun)` → candidates →
   `purge_families(confirmNames:names[])`.
9. «Массовая правка по десяткам/сотням семейств» — `start_job(action:""map_family_parameters"")`
   (до 200 family units); поштучный тул — для 1–5 семейств.
10. «Переведи семейство на ФОП заказчика» (семейный путь по умолчанию):
   отбор ЦЕЛИ — `find_families_with_parameter(includeInstanceParameters:true, placedOnly:true,
   parameterScope:""family+"", summaryOnly:true)` — ТОЛЬКО размещённые модельные семейства, ВКЛЮЧАЯ
   вложенные ОБЩИЕ (familyIsShared — обычные Family проекта: один reload обновляет всех;
   не-Общие вложения из проекта недостижимы) (марки и неразмещённая библиотека — отдельно, только по просьбе) →
   `list_shared_parameters(nameContains:""<часть имени ФОП>"")` →
   `start_job(action:""map_family_parameters"", spec:{select:{categoryNames:[…], placedOnly:true}, mappings:[…]})`
   с `createTarget:true` и `skipIfSourceMissing:true` (одной джобой: `createTarget` наследует scope
   тип/экземпляр от источника для отсутствующего целевого параметра — если же целевой параметр уже
   есть в семействе с другим scope, задай `target.scope` явно; формульный источник авто-эскалируется
   в `formula_repointed`, исходные формулы не трогаются) → read-back (`get_family_parameters(sharedOnly:true, compact:true)`).
   Для **системных семейств** (трубы, воздуховоды, стены — у них нет `.rfa`) сверь существующие проектные
   привязки целевого ФОП с исходным стандартом (`list_project_parameters(compact:true)`): при расхождении
   `type↔instance` выровняй через `rebind_project_parameter`, затем перенеси значения через `remap_parameter_values`.
11. «Сколько семейств на PREFIX_/BP_/BIM_»: `find_families_with_parameter(parameterName:""PREFIX_"",
   match:""prefix"", includeInstanceParameters:true, compact:true, summary:true)` → `byPrefix`,
   `familiesWithoutAnyShared`; перенос — `replace_family_parameter` (не `map_family_parameters`:
   тот копирует значения, а не перепривязывает определение).

### Что нельзя
- Править семейство через `Parameter.Set` без `FamilyManager` — значения не запишутся.
- Ставить значение параметру с формулой, не сняв формулу.
- Удалять типы с экземплярами `force=true` без явного согласия.
- Загружать .rfa из непроверенных источников без указания пользователя.
";
}

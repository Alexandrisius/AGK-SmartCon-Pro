---
module: models-index
---
# Доменные модели

> **Загружать:** при работе с моделями данных.
> **Правило:** Не создавай новые доменные классы без добавления их в один из файлов ниже.

Все модели живут в `SmartCon.Core/Models/` и `SmartCon.Core/Math/`. Используют только типы из .NET и собственные типы Core.
Исключение: `ElementId`, `XYZ`, `Domain`, `BuiltInParameter`, `ForgeTypeId` — value-типы Revit, допустимые в Core через compile-time ссылку на API (без runtime-зависимости, I-09).

## Файлы по модулям

| Файл | Что внутри | Источник в коде |
|---|---|---|
| [`pipeconnect.md`](pipeconnect.md) | Модели флагманского модуля PipeConnect: ConnectorProxy, PipeConnectionSession, Fitting*, Chain* | `SmartCon.Core/Models/` (root) |
| [`project-management.md`](project-management.md) | Share Project, FileNameTemplate, FieldDefinition, PurgeOptions | `SmartCon.Core/Models/` (root) |
| [`family-manager/`](family-manager/README.md) | Каталог семейств, атрибуты, импорт, батч-операции, метаданные (10 тематических файлов) | `SmartCon.Core/Models/FamilyManager/` |
| [`family-manager-rbac.md`](family-manager-rbac.md) | RBAC: DbUser, UserIdentity, DbAccessDeniedException | `SmartCon.Core/Models/FamilyManager/Rbac/` |
| [`family-manager-loadable.md`](family-manager-loadable.md) | Loadable Family Import (Phase 22): LoadableFamilyInfo, SelectedElementsAnalysis | `SmartCon.Core/Models/FamilyManager/` |
| [`system-families.md`](system-families.md) | System Families Import: CategoryAnalysis, SelectedSystemType, SystemFamilyImportResult | `SmartCon.Core/Models/FamilyManager/SystemFamilies/` |
| [`formula-engine.md`](formula-engine.md) | AST парсер формул Revit: Token, AstNode, Solver | `SmartCon.Core/Math/FormulaEngine/` |
| [`math-utilities.md`](math-utilities.md) | Vec3, ConnectorAligner, VectorUtils, BestSizeMatcher | `SmartCon.Core/Math/` |
| [`updates.md`](updates.md) | Автообновление через GitHub: PendingUpdate, SemVersion, UpdateInfo | `SmartCon.Core/Models/` (root) |
| [`deployment.md`](deployment.md) | Изоляция зависимостей (ADR-051): SmartConAddinManifest, DependencyConflictAnalyzer | `SmartCon.Core/Deployment/` |
| [`cross-cutting.md`](cross-cutting.md) | CtcGuesser, ElementIdEqualityComparer, FamilyMetadataFormat, JsonOptions, ILocalCatalogMigrator, TypeCatalogValueApplier, TypeCatalogValueApplyResult, TypeCatalogValueApplyStatus | `SmartCon.Core/Models/` + `Core/Services/` |
| [`agent.md`](agent.md) | AI-agent harness (ADR-076/077/079): AgentConversation/Message/Plan, ChangeSet, confirmation, компакция, tool cards/catalog, eval, telemetry, LoopGuard; job engine (JobSpec/JobState/JobPreview/JobReport) | `SmartCon.Core/Models/Agent/` + `Core/Services/Agent/` |
| [`floor-heating.md`](floor-heating.md) | Модуль водяного тёплого пола (`agk_fh_core.dll` v3.2): контракты геометрии и этажа, рантовые зоны (`FM-04`), ориентация швов (`CORE-02`), советник балансировки (`CORE-06`), инкрементальный кэш (`FM-07`), теплотехника, гидравлика и планировщик Revit | `SmartCon.Core/Models/FloorHeating/` + `Core/Services/FloorHeating/` |

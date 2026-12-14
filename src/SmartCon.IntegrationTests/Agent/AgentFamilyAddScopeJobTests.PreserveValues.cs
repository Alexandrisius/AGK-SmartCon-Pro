using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using System.Text.Json;
using RevitFamily = Autodesk.Revit.DB.Family;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.IntegrationTests.Support;
using SmartCon.Revit.Agent.Tools.Families;

namespace SmartCon.IntegrationTests.Agent;

/// <summary>
/// Интеграционная проверка универсальной защиты проектных значений (<c>FamilyProjectValuePreserver</c>):
/// при добавлении в .rfa общих параметров, которые ранее существовали только как проектные,
/// Revit сбрасывает значения на типах и экземплярах при LoadFamily — SmartCon обязан
/// автоматически восстановить их (включая разные значения на разных экземплярах).
/// </summary>
public sealed partial class AgentFamilyAddScopeJobTests
{
    [Test]
    public async Task AddJob_PreservesExistingProjectTypeAndInstanceValuesAcrossReload()
    {
        const string typeParamName = "SC_Preserved_TypeTag";
        const string instParamName = "SC_Preserved_InstTag";
        const string formulaParamName = "SC_Preserved_FormulaTag";
        const string familyName = FamilyPrefix + "Preserve_1";

        var seed = FamilySeed.Create(Application, Doc, familyName, out var reason);
        if (seed is null)
            Skip.Test(reason ?? "Family template or family document creation is unavailable");
        _seeds.Add(seed!);

        var family = (RevitFamily)Doc.GetElement(ElementIdCompat.Create(seed!.FamilyId))!;
        var familyCategory = family.FamilyCategory;
        if (familyCategory is null)
            Skip.Test("У загруженного семейства нет категории");

        using var sharedFile = SharedParameterFileScope.Create(Application);
        var typeGuid = Guid.Parse("A1E45D11-3F12-4A9E-8C21-101010101001");
        var instGuid = Guid.Parse("A1E45D11-3F12-4A9E-8C21-101010101002");
        var formulaGuid = Guid.Parse("A1E45D11-3F12-4A9E-8C21-101010101003");

        string inst1Uid;
        string inst2Uid;
        using (var tx = new Transaction(Doc, "Bind project shared params and place two instances"))
        {
            tx.Start();
            var file = Application.OpenSharedParameterFile()!;
            var group = file.Groups.Create("SC_PreserveGroup");

            var typeDef = (ExternalDefinition)group.Definitions.Create(
                new ExternalDefinitionCreationOptions(typeParamName, SpecTypeId.String.Text) { GUID = typeGuid });
            var instDef = (ExternalDefinition)group.Definitions.Create(
                new ExternalDefinitionCreationOptions(instParamName, SpecTypeId.String.Text) { GUID = instGuid });
            var formulaDef = (ExternalDefinition)group.Definitions.Create(
                new ExternalDefinitionCreationOptions(formulaParamName, SpecTypeId.String.Text) { GUID = formulaGuid });

            var categories = Application.Create.NewCategorySet();
            categories.Insert(familyCategory!);

            if (!Doc.ParameterBindings.Insert(typeDef, Application.Create.NewTypeBinding(categories))
                || !Doc.ParameterBindings.Insert(instDef, Application.Create.NewInstanceBinding(categories))
                || !Doc.ParameterBindings.Insert(formulaDef, Application.Create.NewTypeBinding(categories)))
            {
                tx.RollBack();
                Skip.Test("Revit не привязал тестовые общие параметры к категории семейства");
            }

            Doc.Regenerate();

            var symbol = family.GetFamilySymbolIds()
                .Select(id => Doc.GetElement(id) as FamilySymbol)
                .First(s => s is not null && string.Equals(s.Name, FamilySeed.Type1, StringComparison.Ordinal))!;
            if (!symbol.IsActive)
                symbol.Activate();

            symbol.get_Parameter(typeGuid)!.Set("ManualTypeValue_42");
            symbol.get_Parameter(formulaGuid)!.Set("ManualWillBeOverwritten");

            var inst1 = Doc.Create.NewFamilyInstance(new XYZ(0, 0, 0), symbol, StructuralType.NonStructural);
            var inst2 = Doc.Create.NewFamilyInstance(new XYZ(5, 0, 0), symbol, StructuralType.NonStructural);
            inst1.get_Parameter(instGuid)!.Set("InstAlpha_Unique");
            inst2.get_Parameter(instGuid)!.Set("InstBeta_Unique");

            inst1Uid = inst1.UniqueId;
            inst2Uid = inst2.UniqueId;
            tx.Commit();
        }

        var specJson =
            "{\"select\":{\"familyNames\":[\"" + familyName + "\"],\"placedOnly\":true},\"parameters\":[" +
            "{\"name\":\"" + typeParamName + "\",\"storageType\":\"text\",\"isShared\":true,\"isInstance\":false}," +
            "{\"name\":\"" + instParamName + "\",\"storageType\":\"text\",\"isShared\":true,\"isInstance\":true}," +
            "{\"name\":\"" + formulaParamName + "\",\"storageType\":\"text\",\"isShared\":true,\"isInstance\":false,\"formula\":\"\\\"AutoFormula\\\"\"}]}";

        var preview = Runner.Start(
            new JobSpec
            {
                DocumentId = DocumentId,
                Action = "add_family_parameter",
                Mode = JobMode.Preview,
                SpecJson = specJson,
                Options = Options()
            },
            Doc);
        await Assert.That(preview.Success).IsTrue();
        var jobId = preview.Job!.JobId;
        Runner.RunToCompletion(Doc, TimeSpan.FromMinutes(3));

        var previewRecord = await Store.GetAsync(jobId, CancellationToken.None);
        await Assert.That(previewRecord!.State).IsEqualTo(JobState.PreviewReady);
        var previewItems = await Store.LoadAllItemsAsync(jobId, CancellationToken.None);
        var previewUnit = JobJson.Deserialize<JobUnitPreview>(previewItems[0].PreviewJson)!;

        // Превью предупреждает и об авто-восстановлении обычных параметров, и о перезаписи формульного.
        await Assert.That(previewUnit.Warnings.Any(w => w.Contains(typeParamName) && w.Contains("auto-restore"))).IsTrue();
        await Assert.That(previewUnit.Warnings.Any(w => w.Contains(instParamName) && w.Contains("auto-restore"))).IsTrue();
        await Assert.That(previewUnit.Warnings.Any(w => w.Contains(formulaParamName) && w.Contains("will overwrite them"))).IsTrue();

        var previewData = JobJson.Deserialize<JobPreview>(previewRecord.PreviewJson)!;
        var apply = Runner.Start(
            new JobSpec
            {
                DocumentId = DocumentId,
                Action = "add_family_parameter",
                Mode = JobMode.Apply,
                SpecJson = specJson,
                PreviewDigest = previewData.Digest,
                Options = Options()
            },
            Doc);
        await Assert.That(apply.Success).IsTrue();
        Runner.RunToCompletion(Doc, TimeSpan.FromMinutes(3));

        var applyItems = await Store.LoadAllItemsAsync(apply.Job!.JobId, CancellationToken.None);
        await Assert.That(applyItems[0].State).IsEqualTo(JobItemState.Done);

        // Проверяем, что типовое и оба разных экземплярных значения выжили после LoadFamily.
        var reloadedFamily = new FilteredElementCollector(Doc)
            .OfClass(typeof(RevitFamily))
            .Cast<RevitFamily>()
            .First(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase));
        var reloadedSymbol = reloadedFamily.GetFamilySymbolIds()
            .Select(id => Doc.GetElement(id) as FamilySymbol)
            .First(s => s is not null && string.Equals(s.Name, FamilySeed.Type1, StringComparison.Ordinal))!;

        await Assert.That(reloadedSymbol.get_Parameter(typeGuid)!.AsString()).IsEqualTo("ManualTypeValue_42");
        await Assert.That(reloadedSymbol.get_Parameter(formulaGuid)!.AsString()).IsEqualTo("AutoFormula");

        var reloadedInst1 = Doc.GetElement(inst1Uid)!;
        var reloadedInst2 = Doc.GetElement(inst2Uid)!;
        await Assert.That(reloadedInst1.get_Parameter(instGuid)!.AsString()).IsEqualTo("InstAlpha_Unique");
        await Assert.That(reloadedInst2.get_Parameter(instGuid)!.AsString()).IsEqualTo("InstBeta_Unique");
    }

    /// <summary>
    /// Регрессия по реальной модели ХС (инцидент Группы Б): если общий параметр привязан в проекте
    /// по ЭКЗЕМПЛЯРУ, а в .rfa добавляется по ТИПУ, SmartCon обязан предупредить о SCOPE CONFLICT/MISMATCH
    /// на Preview, автоматически перенести однородные значения на тип после LoadFamily и явно сообщить
    /// о неоднородных экземплярных значениях, которые нельзя вместить в параметр типа.
    /// </summary>
    [Test]
    public async Task AddJob_CrossScopeInstanceToType_MigratesUniformValuesAndWarnsHeterogeneous()
    {
        const string uniformParamName = "SC_CrossScope_Uniform";
        const string heteroParamName = "SC_CrossScope_Hetero";
        const string familyName = FamilyPrefix + "CrossScope_1";

        var seed = FamilySeed.Create(Application, Doc, familyName, out var reason);
        if (seed is null)
            Skip.Test(reason ?? "Family template or family document creation is unavailable");
        _seeds.Add(seed!);

        var family = (RevitFamily)Doc.GetElement(ElementIdCompat.Create(seed!.FamilyId))!;
        var familyCategory = family.FamilyCategory;
        if (familyCategory is null)
            Skip.Test("У загруженного семейства нет категории");

        using var sharedFile = SharedParameterFileScope.Create(Application);
        var uniformGuid = Guid.Parse("A1E45D11-3F12-4A9E-8C21-202020202001");
        var heteroGuid = Guid.Parse("A1E45D11-3F12-4A9E-8C21-202020202002");

        using (var tx = new Transaction(Doc, "Bind instance project params and place two instances"))
        {
            tx.Start();
            var file = Application.OpenSharedParameterFile()!;
            var group = file.Groups.Create("SC_CrossScopeGroup");

            var uniformDef = (ExternalDefinition)group.Definitions.Create(
                new ExternalDefinitionCreationOptions(uniformParamName, SpecTypeId.String.Text) { GUID = uniformGuid });
            var heteroDef = (ExternalDefinition)group.Definitions.Create(
                new ExternalDefinitionCreationOptions(heteroParamName, SpecTypeId.String.Text) { GUID = heteroGuid });

            var categories = Application.Create.NewCategorySet();
            categories.Insert(familyCategory!);

            if (!Doc.ParameterBindings.Insert(uniformDef, Application.Create.NewInstanceBinding(categories))
                || !Doc.ParameterBindings.Insert(heteroDef, Application.Create.NewInstanceBinding(categories)))
            {
                tx.RollBack();
                Skip.Test("Revit не привязал тестовые общие параметры по экземпляру");
            }

            Doc.Regenerate();

            var symbol = family.GetFamilySymbolIds()
                .Select(id => Doc.GetElement(id) as FamilySymbol)
                .First(s => s is not null && string.Equals(s.Name, FamilySeed.Type1, StringComparison.Ordinal))!;
            if (!symbol.IsActive)
                symbol.Activate();

            var inst1 = Doc.Create.NewFamilyInstance(new XYZ(0, 0, 0), symbol, StructuralType.NonStructural);
            var inst2 = Doc.Create.NewFamilyInstance(new XYZ(5, 0, 0), symbol, StructuralType.NonStructural);
            // Однородное значение на обоих экземплярах одного типа — должно автоматически мигрировать на тип.
            inst1.get_Parameter(uniformGuid)!.Set("UniformInstValue_77");
            inst2.get_Parameter(uniformGuid)!.Set("UniformInstValue_77");
            // Разные значения на экземплярах одного типа — обязано дать предупреждение о потере различий.
            inst1.get_Parameter(heteroGuid)!.Set("DiffValue_A");
            inst2.get_Parameter(heteroGuid)!.Set("DiffValue_B");
            tx.Commit();
        }

        // Добавляем оба параметра в .rfa как ТИПОВЫЕ (isInstance=false) при экземплярной привязке в проекте.
        var specJson =
            "{\"select\":{\"familyNames\":[\"" + familyName + "\"],\"placedOnly\":true},\"parameters\":[" +
            "{\"name\":\"" + uniformParamName + "\",\"storageType\":\"text\",\"isShared\":true,\"isInstance\":false}," +
            "{\"name\":\"" + heteroParamName + "\",\"storageType\":\"text\",\"isShared\":true,\"isInstance\":false}]}";

        var preview = Runner.Start(
            new JobSpec
            {
                DocumentId = DocumentId,
                Action = "add_family_parameter",
                Mode = JobMode.Preview,
                SpecJson = specJson,
                Options = Options()
            },
            Doc);
        await Assert.That(preview.Success).IsTrue();
        var jobId = preview.Job!.JobId;
        Runner.RunToCompletion(Doc, TimeSpan.FromMinutes(3));

        var previewRecord = await Store.GetAsync(jobId, CancellationToken.None);
        await Assert.That(previewRecord!.State).IsEqualTo(JobState.PreviewReady);
        var previewItems = await Store.LoadAllItemsAsync(jobId, CancellationToken.None);
        var previewUnit = JobJson.Deserialize<JobUnitPreview>(previewItems[0].PreviewJson)!;

        // Превью предупреждает и о SCOPE MISMATCH привязки, и об авто-миграции однородного, и о потере неоднородного.
        await Assert.That(previewUnit.Warnings.Any(w => w.Contains(uniformParamName) && w.Contains("SCOPE MISMATCH"))).IsTrue();
        await Assert.That(previewUnit.Warnings.Any(w => w.Contains(uniformParamName) && w.Contains("SCOPE CONFLICT") && w.Contains("auto-migrate"))).IsTrue();
        await Assert.That(previewUnit.Warnings.Any(w => w.Contains(heteroParamName) && w.Contains("DIFFERENT values per instance"))).IsTrue();

        var previewData = JobJson.Deserialize<JobPreview>(previewRecord.PreviewJson)!;
        var apply = Runner.Start(
            new JobSpec
            {
                DocumentId = DocumentId,
                Action = "add_family_parameter",
                Mode = JobMode.Apply,
                SpecJson = specJson,
                PreviewDigest = previewData.Digest,
                Options = Options()
            },
            Doc);
        await Assert.That(apply.Success).IsTrue();
        Runner.RunToCompletion(Doc, TimeSpan.FromMinutes(3));

        var applyItems = await Store.LoadAllItemsAsync(apply.Job!.JobId, CancellationToken.None);
        await Assert.That(applyItems[0].State).IsEqualTo(JobItemState.Done);
        var applyWarnings = JobJson.Deserialize<List<string>>(applyItems[0].ApplyWarningsJson) ?? new List<string>();
        await Assert.That(applyWarnings.Any(w => w.Contains("Auto-migrated") && w.Contains(uniformParamName))).IsTrue();
        await Assert.That(applyWarnings.Any(w => w.Contains("per-instance differences could not be preserved") && w.Contains(heteroParamName))).IsTrue();

        // Однородное экземплярное значение должно оказаться на типоразмере после LoadFamily.
        var reloadedFamily = new FilteredElementCollector(Doc)
            .OfClass(typeof(RevitFamily))
            .Cast<RevitFamily>()
            .First(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase));
        var reloadedSymbol = reloadedFamily.GetFamilySymbolIds()
            .Select(id => Doc.GetElement(id) as FamilySymbol)
            .First(s => s is not null && string.Equals(s.Name, FamilySeed.Type1, StringComparison.Ordinal))!;

        await Assert.That(reloadedSymbol.get_Parameter(uniformGuid)!.AsString()).IsEqualTo("UniformInstValue_77");
    }

    /// <summary>
    /// Проверяет, что одиночный инструмент <see cref="AddFamilyParameterTool"/> также предупреждает на dryRun
    /// и автоматически переносит однородные проектные экземплярные значения при добавлении параметра типа.
    /// </summary>
    [Test]
    public async Task AddTool_SingleCall_PreservesAndMigratesProjectValuesAcrossReload()
    {
        const string paramName = "SC_SingleTool_CrossScope";
        const string familyName = FamilyPrefix + "SingleTool_1";

        var seed = FamilySeed.Create(Application, Doc, familyName, out var reason);
        if (seed is null)
            Skip.Test(reason ?? "Family template or family document creation is unavailable");
        _seeds.Add(seed!);

        var family = (RevitFamily)Doc.GetElement(ElementIdCompat.Create(seed!.FamilyId))!;
        var familyCategory = family.FamilyCategory;
        if (familyCategory is null)
            Skip.Test("У загруженного семейства нет категории");

        using var sharedFile = SharedParameterFileScope.Create(Application);
        var paramGuid = Guid.Parse("A1E45D11-3F12-4A9E-8C21-303030303001");

        using (var tx = new Transaction(Doc, "Bind instance param for single AddFamilyParameterTool test"))
        {
            tx.Start();
            var file = Application.OpenSharedParameterFile()!;
            var group = file.Groups.Create("SC_SingleToolGroup");
            var def = (ExternalDefinition)group.Definitions.Create(
                new ExternalDefinitionCreationOptions(paramName, SpecTypeId.String.Text) { GUID = paramGuid });
            var categories = Application.Create.NewCategorySet();
            categories.Insert(familyCategory!);
            if (!Doc.ParameterBindings.Insert(def, Application.Create.NewInstanceBinding(categories)))
            {
                tx.RollBack();
                Skip.Test("Revit не привязал тестовый общий параметр");
            }

            Doc.Regenerate();
            var symbol = family.GetFamilySymbolIds()
                .Select(id => Doc.GetElement(id) as FamilySymbol)
                .First(s => s is not null && string.Equals(s.Name, FamilySeed.Type1, StringComparison.Ordinal))!;
            if (!symbol.IsActive)
                symbol.Activate();
            var inst = Doc.Create.NewFamilyInstance(new XYZ(0, 0, 0), symbol, StructuralType.NonStructural);
            inst.get_Parameter(paramGuid)!.Set("SingleToolSavedValue");
            tx.Commit();
        }

        var changeSets = new SmartCon.Agent.Services.Storage.SqliteAgentChangeSetStore(_database!);
        var tool = new AddFamilyParameterTool(new StubRevitContext(Doc), _transactions!, changeSets);

        var dryArgs = JsonDocument.Parse(
            "{\"familyName\":\"" + familyName + "\",\"name\":\"" + paramName +
            "\",\"storageType\":\"text\",\"isShared\":true,\"isInstance\":false,\"dryRun\":true}").RootElement;
        var dryResult = tool.ExecuteForTests(dryArgs, approved: false, CancellationToken.None);
        await Assert.That(dryResult.Success).IsTrue();
        await Assert.That(dryResult.Warnings.Any(w => w.Contains("SCOPE CONFLICT") && w.Contains(paramName))).IsTrue();

        var applyArgs = JsonDocument.Parse(
            "{\"familyName\":\"" + familyName + "\",\"name\":\"" + paramName +
            "\",\"storageType\":\"text\",\"isShared\":true,\"isInstance\":false,\"dryRun\":false}").RootElement;
        var applyResult = tool.ExecuteForTests(applyArgs, approved: true, CancellationToken.None);
        await Assert.That(applyResult.Success).IsTrue();
        await Assert.That(applyResult.Warnings.Any(w => w.Contains("Auto-migrated") && w.Contains(paramName))).IsTrue();

        var reloadedFamily = new FilteredElementCollector(Doc)
            .OfClass(typeof(RevitFamily))
            .Cast<RevitFamily>()
            .First(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase));
        var reloadedSymbol = reloadedFamily.GetFamilySymbolIds()
            .Select(id => Doc.GetElement(id) as FamilySymbol)
            .First(s => s is not null && string.Equals(s.Name, FamilySeed.Type1, StringComparison.Ordinal))!;
        await Assert.That(reloadedSymbol.get_Parameter(paramGuid)!.AsString()).IsEqualTo("SingleToolSavedValue");
    }

    /// <summary>
    /// Проверяет обратный кросс-scope перенос <c>type (в проекте) → instance (в семействе)</c>:
    /// SmartCon предупреждает о SCOPE CONFLICT на Preview и после LoadFamily копирует типовое значение
    /// на все размещённые экземпляры этого типоразмера.
    /// </summary>
    [Test]
    public async Task AddJob_CrossScopeTypeToInstance_MigratesTypeValuesToPlacedInstances()
    {
        const string paramName = "SC_CrossScope_TypeToInst";
        const string familyName = FamilyPrefix + "TypeToInst_1";

        var seed = FamilySeed.Create(Application, Doc, familyName, out var reason);
        if (seed is null)
            Skip.Test(reason ?? "Family template or family document creation is unavailable");
        _seeds.Add(seed!);

        var family = (RevitFamily)Doc.GetElement(ElementIdCompat.Create(seed!.FamilyId))!;
        var familyCategory = family.FamilyCategory;
        if (familyCategory is null)
            Skip.Test("У загруженного семейства нет категории");

        using var sharedFile = SharedParameterFileScope.Create(Application);
        var paramGuid = Guid.Parse("A1E45D11-3F12-4A9E-8C21-404040404001");
        string inst1Uid;
        string inst2Uid;

        using (var tx = new Transaction(Doc, "Bind type project param and place two instances"))
        {
            tx.Start();
            var file = Application.OpenSharedParameterFile()!;
            var group = file.Groups.Create("SC_TypeToInstGroup");
            var def = (ExternalDefinition)group.Definitions.Create(
                new ExternalDefinitionCreationOptions(paramName, SpecTypeId.String.Text) { GUID = paramGuid });
            var categories = Application.Create.NewCategorySet();
            categories.Insert(familyCategory!);
            if (!Doc.ParameterBindings.Insert(def, Application.Create.NewTypeBinding(categories)))
            {
                tx.RollBack();
                Skip.Test("Revit не привязал тестовый общий параметр по типу");
            }

            Doc.Regenerate();
            var symbol = family.GetFamilySymbolIds()
                .Select(id => Doc.GetElement(id) as FamilySymbol)
                .First(s => s is not null && string.Equals(s.Name, FamilySeed.Type1, StringComparison.Ordinal))!;
            if (!symbol.IsActive)
                symbol.Activate();

            symbol.get_Parameter(paramGuid)!.Set("TypeValueForAllInstances");
            var inst1 = Doc.Create.NewFamilyInstance(new XYZ(0, 0, 0), symbol, StructuralType.NonStructural);
            var inst2 = Doc.Create.NewFamilyInstance(new XYZ(5, 0, 0), symbol, StructuralType.NonStructural);
            inst1Uid = inst1.UniqueId;
            inst2Uid = inst2.UniqueId;
            tx.Commit();
        }

        // Добавляем общий параметр в .rfa как ЭКЗЕМПЛЯРНЫЙ (isInstance=true) при типовой привязке в проекте.
        var specJson =
            "{\"select\":{\"familyNames\":[\"" + familyName + "\"],\"placedOnly\":true},\"parameters\":[" +
            "{\"name\":\"" + paramName + "\",\"storageType\":\"text\",\"isShared\":true,\"isInstance\":true}]}";

        var preview = Runner.Start(
            new JobSpec
            {
                DocumentId = DocumentId,
                Action = "add_family_parameter",
                Mode = JobMode.Preview,
                SpecJson = specJson,
                Options = Options()
            },
            Doc);
        await Assert.That(preview.Success).IsTrue();
        var jobId = preview.Job!.JobId;
        Runner.RunToCompletion(Doc, TimeSpan.FromMinutes(3));

        var previewRecord = await Store.GetAsync(jobId, CancellationToken.None);
        var previewItems = await Store.LoadAllItemsAsync(jobId, CancellationToken.None);
        var previewUnit = JobJson.Deserialize<JobUnitPreview>(previewItems[0].PreviewJson)!;
        await Assert.That(previewUnit.Warnings.Any(w => w.Contains(paramName) && w.Contains("SCOPE MISMATCH"))).IsTrue();
        await Assert.That(previewUnit.Warnings.Any(w => w.Contains(paramName) && w.Contains("SCOPE CONFLICT") && w.Contains("auto-migrate"))).IsTrue();

        var previewData = JobJson.Deserialize<JobPreview>(previewRecord!.PreviewJson)!;
        var apply = Runner.Start(
            new JobSpec
            {
                DocumentId = DocumentId,
                Action = "add_family_parameter",
                Mode = JobMode.Apply,
                SpecJson = specJson,
                PreviewDigest = previewData.Digest,
                Options = Options()
            },
            Doc);
        await Assert.That(apply.Success).IsTrue();
        Runner.RunToCompletion(Doc, TimeSpan.FromMinutes(3));

        var applyItems = await Store.LoadAllItemsAsync(apply.Job!.JobId, CancellationToken.None);
        await Assert.That(applyItems[0].State).IsEqualTo(JobItemState.Done);
        var applyWarnings = JobJson.Deserialize<List<string>>(applyItems[0].ApplyWarningsJson) ?? new List<string>();
        await Assert.That(applyWarnings.Any(w => w.Contains("Auto-migrated") && w.Contains(paramName))).IsTrue();

        // Оба экземпляра должны получить мигрированное типовое значение после LoadFamily.
        await Assert.That(Doc.GetElement(inst1Uid)!.get_Parameter(paramGuid)!.AsString()).IsEqualTo("TypeValueForAllInstances");
        await Assert.That(Doc.GetElement(inst2Uid)!.get_Parameter(paramGuid)!.AsString()).IsEqualTo("TypeValueForAllInstances");
    }
}

using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using RevitFamily = Autodesk.Revit.DB.Family;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.IntegrationTests.Support;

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
}

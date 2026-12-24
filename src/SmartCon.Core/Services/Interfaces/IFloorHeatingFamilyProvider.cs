using Autodesk.Revit.DB;

namespace SmartCon.Core.Services.Interfaces;

/// <summary>
/// Провайдер встроенных семейств тёплого пола (PEX-отвод и омега-калач), поставляемых в ресурсах плагина,
/// чтобы пользователь мог работать автономно без ручного поиска и подгрузки семейств.
/// </summary>
public interface IFloorHeatingFamilyProvider
{
    /// <summary>
    /// Ищет загруженное семейство по имени в проекте либо загружает его из встроенного ресурса сборки.
    /// Возвращает <see cref="ElementId"/> найденного/загруженного семейства или <c>null</c>, если ресурс не найден.
    /// </summary>
    ElementId? EnsureFamilyLoadedFromResource(
        Document doc,
        string familyName,
        System.Reflection.Assembly resourceAssembly,
        string manifestResourceName);

    /// <summary>
    /// Извлекает поток встроенного ресурса во временный файл с расширением <c>.rfa</c>,
    /// загружает семейство через <c>doc.LoadFamily</c> и гарантированно удаляет временный файл.
    /// </summary>
    ElementId? LoadFamilyFromFile(Document doc, string rfaFilePath);

    /// <summary>
    /// Добавляет (или поднимает на первую позицию) правило отвода в настройках трассировки <c>PipeType</c>
    /// для заданного <c>FamilySymbol.Id</c>.
    /// </summary>
    bool TryAssignElbowRoutingRule(
        Document doc,
        ElementId pipeTypeId,
        ElementId elbowSymbolId,
        string ruleDescription = "SmartCon PEX Bend");

    /// <summary>
    /// Ищет загруженный типоразмер (<c>FamilySymbol.Id</c>) параметрического семейства фитинга
    /// по имени семейства и предпочтительному номиналу в мм (например <c>100/150/200/250</c>).
    /// </summary>
    ElementId? FindFittingSymbolId(
        Document doc,
        string familyName,
        int? preferredNominalMm = null);
}

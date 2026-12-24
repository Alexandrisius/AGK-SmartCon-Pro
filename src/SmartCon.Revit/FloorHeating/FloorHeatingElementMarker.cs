using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using SmartCon.Core.Compatibility;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Скрытый служебный маркер элементов, сгенерированных модулем тёплого пола SmartCon.
/// Хранится в <see cref="ExtensibleStorage"/> — невидим для пользователя, не занимает параметр
/// <c>Comments</c> или пользовательские общие параметры и защищён от случайного ручного редактирования.
/// </summary>
internal static class FloorHeatingElementMarker
{
    /// <summary>Уникальный идентификатор схемы (не изменять после выпуска).</summary>
    public static readonly Guid SchemaGuid = new("7C9E1B42-8F3A-4D56-B2E1-9A0C4F8D3E11");

    /// <summary>Имя схемы в документе Revit.</summary>
    public const string SchemaName = "SmartConFloorHeatingElementSchema";

    /// <summary>Идентификатор поставщика (≥4 символов, по соглашению с <c>FittingMappingSchema</c>).</summary>
    public const string VendorId = "AGKSMARTCON";

    private const string FieldGenerationTag = "GenerationTag";
    private const string FieldCollectorId = "CollectorId";
    private const string FieldCircuitIndex = "CircuitIndex";

    /// <summary>Возвращает существующую или регистрирует новую схему маркера в процессе Revit.</summary>
    public static Schema GetOrCreateSchema() => Schema.Lookup(SchemaGuid) ?? BuildSchema();

    /// <summary>
    /// Записывает скрытый маркер генерации на элемент (<see cref="Autodesk.Revit.DB.Plumbing.Pipe"/>,
    /// <see cref="FamilyInstance"/>, <see cref="ReferencePlane"/> и т.д.).
    /// </summary>
    public static void Mark(Element element, string generationTag, string collectorId, int circuitIndex)
    {
        if (element is null) return;
        var schema = GetOrCreateSchema();
        var entity = new Entity(schema);
        entity.Set(FieldGenerationTag, generationTag ?? string.Empty);
        entity.Set(FieldCollectorId, collectorId ?? string.Empty);
        entity.Set(FieldCircuitIndex, circuitIndex);
        element.SetEntity(entity);
    }

    /// <summary>
    /// Читает скрытый маркер генерации с элемента. Возвращает <c>false</c>, если элемент не создан модулем ТП.
    /// </summary>
    public static bool TryRead(Element element, out string generationTag, out string collectorId, out int circuitIndex)
    {
        generationTag = string.Empty;
        collectorId = string.Empty;
        circuitIndex = -1;
        if (element is null) return false;

        var schema = Schema.Lookup(SchemaGuid);
        if (schema is null) return false;

        var entity = element.GetEntity(schema);
        if (!entity.IsValid()) return false;

        generationTag = entity.Get<string>(FieldGenerationTag) ?? string.Empty;
        collectorId = entity.Get<string>(FieldCollectorId) ?? string.Empty;
        circuitIndex = entity.Get<int>(FieldCircuitIndex);
        return true;
    }

    /// <summary>
    /// Находит все элементы документа с указанным тегом генерации через быстрый
    /// <see cref="ExtensibleStorageFilter"/> (не зависит от <c>Comments</c> и работает на любых категориях).
    /// </summary>
    public static List<ElementId> FindElementIdsByTag(Document doc, string generationTag)
    {
        var result = new List<ElementId>();
        if (doc is null || string.IsNullOrWhiteSpace(generationTag))
            return result;

        var schema = Schema.Lookup(SchemaGuid);
        if (schema is null)
            return result;

        using var filter = new ExtensibleStorageFilter(schema.GUID);
        using var collector = new FilteredElementCollector(doc).WherePasses(filter);
        foreach (var elem in collector)
        {
            if (TryRead(elem, out var tag, out _, out _) &&
                string.Equals(tag, generationTag, StringComparison.Ordinal))
            {
                result.Add(elem.Id);
            }
        }

        return result;
    }

    private static Schema BuildSchema()
    {
        using var builder = new SchemaBuilder(SchemaGuid);
        builder.SetVendorId(VendorId);
        builder.SetSchemaName(SchemaName);
        builder.SetDocumentation("Скрытый маркер элементов напольного отопления, сгенерированных SmartCon (для безопасной перегенерации).");
        // Public-доступ как в FittingMappingSchema: VendorId в .addin = "AGK" (<4 символов).
        builder.SetReadAccessLevel(AccessLevel.Public);
        builder.SetWriteAccessLevel(AccessLevel.Public);

        builder.AddSimpleField(FieldGenerationTag, typeof(string));
        builder.AddSimpleField(FieldCollectorId, typeof(string));
        builder.AddSimpleField(FieldCircuitIndex, typeof(int));
        return builder.Finish();
    }
}

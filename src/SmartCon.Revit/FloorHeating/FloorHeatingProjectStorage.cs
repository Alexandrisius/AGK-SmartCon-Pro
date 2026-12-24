using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Постоянное хранилище инженерных настроек тёплого пола (<see cref="FhProjectSettings"/>)
/// внутри самого файла проекта Revit (<see cref="DataStorage"/> + <see cref="ExtensibleStorage"/>),
/// по тому же принципу, что и таблица фитингов <c>PipeConnect</c>.
/// </summary>
public static class FloorHeatingProjectStorage
{
    /// <summary>Уникальный идентификатор схемы настроек проекта (не менять после выпуска).</summary>
    public static readonly Guid SchemaGuid = new("B4A2D8E1-6C53-49F2-A81D-3E7B9C0F4221");

    /// <summary>Имя схемы в документе Revit.</summary>
    public const string SchemaName = "SmartConFloorHeatingProjectSettingsSchema";

    private const string VendorId = "AGKSMARTCON";
    private const string FieldJson = "SettingsJson";
    private const string StorageName = "SmartCon_FloorHeating_Settings";

    /// <summary>
    /// Загружает сохранённые настройки тёплого пола из <paramref name="doc"/>
    /// либо возвращает настройки по умолчанию, если проект ещё не настраивался.
    /// </summary>
    public static FhProjectSettings Load(Document doc)
    {
        if (doc is null) return new FhProjectSettings();

        try
        {
            var schema = Schema.Lookup(SchemaGuid);
            if (schema is null) return new FhProjectSettings();

            var storage = FindStorage(doc);
            if (storage is null) return new FhProjectSettings();

            var entity = storage.GetEntity(schema);
            if (!entity.IsValid()) return new FhProjectSettings();

            var json = entity.Get<string>(FieldJson);
            if (string.IsNullOrWhiteSpace(json)) return new FhProjectSettings();

            return FloorHeatingJsonSerializer.DeserializeProjectSettings(json);
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "Не удалось прочитать настройки FloorHeating из ExtensibleStorage: " + ex.Message +
                " [Action: используются настройки по умолчанию]");
            return new FhProjectSettings();
        }
    }

    /// <summary>
    /// Сохраняет настройки тёплого пола внутри <paramref name="doc"/> в одной транзакции через <paramref name="txService"/> (I-03).
    /// </summary>
    public static void Save(Document doc, ITransactionService txService, FhProjectSettings settings)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (txService is null) throw new ArgumentNullException(nameof(txService));
        if (settings is null) throw new ArgumentNullException(nameof(settings));

        var toSave = settings.SchemaVersion < FhProjectSettings.CurrentSchemaVersion
            ? settings with { SchemaVersion = FhProjectSettings.CurrentSchemaVersion }
            : settings;
        var json = FloorHeatingJsonSerializer.SerializeProjectSettings(toSave, indented: false);
        txService.RunInTransaction(doc, "SmartCon: сохранить настройки тёплого пола", d =>
        {
            var schema = Schema.Lookup(SchemaGuid) ?? BuildSchema();
            var storage = FindStorage(d);
            if (storage is null)
            {
                storage = DataStorage.Create(d);
                storage.Name = StorageName;
            }

            var entity = new Entity(schema);
            entity.Set(FieldJson, json);
            storage.SetEntity(entity);
        });
    }

    private static DataStorage? FindStorage(Document doc)
    {
        using var col = new FilteredElementCollector(doc).OfClass(typeof(DataStorage));
        foreach (var e in col)
        {
            if (e is DataStorage ds && string.Equals(ds.Name, StorageName, StringComparison.Ordinal))
                return ds;
        }
        return null;
    }

    private static Schema BuildSchema()
    {
        using var builder = new SchemaBuilder(SchemaGuid);
        builder.SetVendorId(VendorId);
        builder.SetSchemaName(SchemaName);
        builder.SetDocumentation("Настройки модуля напольного отопления SmartCon (пирог пола, коллекторы, помещения, покрытия, теплопотери).");
        builder.SetReadAccessLevel(AccessLevel.Public);
        builder.SetWriteAccessLevel(AccessLevel.Public);
        builder.AddSimpleField(FieldJson, typeof(string));
        return builder.Finish();
    }
}

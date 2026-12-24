using Autodesk.Revit.DB;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.Interfaces;

/// <summary>
/// Сервис жёсткого построения 3D-труб, отводов, U-калачей и S-уток напольного отопления в Revit.
/// Использует opaque-параметр <see cref="Document"/> в соответствии с правилом чистоты Core (I-09).
/// </summary>
public interface IFloorHeatingLayoutBuilder
{
    /// <summary>
    /// Строит контуры одного помещения по результату раскладки ядра.
    /// Все транзакции выполняются через <see cref="ITransactionService"/> (I-03).
    /// </summary>
    FhLayoutBuildResult Build(
        Document doc,
        FhRoomLayoutResult layout,
        FhBuildOptions? options = null);

    /// <summary>
    /// Строит весь этаж по жёсткому плану <see cref="FhRevitFloorPlan"/>
    /// (<c>Pipe + Elbow + UTurn + SBend</c> без <c>FlexPipe</c>, включая вертикальные переходы <c>ΔZ</c>).
    /// При <see cref="FhBuildOptions.RequireFullyRigidBuild"/> отвергает нежёсткий план с явной диагностикой.
    /// </summary>
    FhLayoutBuildResult BuildFloorPlan(
        Document doc,
        FhRevitFloorPlan floorPlan,
        FhBuildOptions? options = null);

    /// <summary>
    /// Строит контуры помещения напрямую из JSON-строки, возвращённой ядром <c>AGK.FloorHeating.Core</c>.
    /// </summary>
    FhLayoutBuildResult BuildFromJson(
        Document doc,
        string layoutJson,
        FhBuildOptions? options = null);

    /// <summary>
    /// Удаляет ранее сгенерированные элементы по тегу комментария (<see cref="FhBuildOptions.GenerationTag"/>).
    /// </summary>
    int ClearGenerated(Document doc, string generationTag);
}

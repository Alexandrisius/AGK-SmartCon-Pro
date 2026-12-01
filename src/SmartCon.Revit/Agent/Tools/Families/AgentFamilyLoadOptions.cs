using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;

namespace SmartCon.Revit.Agent.Tools.Families;

/// <summary>
/// Единые параметры перезагрузки семейств для инструментов и отката агента:
/// управляют перезаписью параметров и приоритетом загружаемого семейства при конфликте вложенных.
/// </summary>
internal sealed class AgentFamilyLoadOptions : IFamilyLoadOptions
{
    private readonly bool _overwrite;

    /// <summary>
    /// Создаёт параметры загрузки семейства; по умолчанию разрешает перезапись существующего семейства и параметров.
    /// </summary>
    public AgentFamilyLoadOptions(bool overwrite = true)
    {
        _overwrite = overwrite;
    }

    /// <inheritdoc />
    public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
    {
        overwriteParameterValues = _overwrite;
        return _overwrite;
    }

    /// <inheritdoc />
    public bool OnSharedFamilyFound(
        RevitFamily sharedFamily,
        bool familyInUse,
        out FamilySource source,
        out bool overwriteParameterValues)
    {
        source = FamilySource.Family;
        overwriteParameterValues = _overwrite;
        return _overwrite;
    }
}

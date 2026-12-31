using System.Globalization;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Словарь русской локализации всех кодов диагностик ядра, аудитора сборки Revit,
/// ошибок подготовки <c>RevitFloorPlan</c> и кодов лицензирования <c>agk_fh_core.dll</c>.
/// Используется при работе с релизной защищённой DLL (<c>stealth-strings</c>), в которой
/// человекочитаемые строки вырезаны из бинарника.
/// </summary>
public static class FloorHeatingDiagnosticLocalizer
{
    /// <summary>Возвращает локализованное пояснение для кода ошибки лицензирования или FFI.</summary>
    public static string LocalizeErrorCode(string? code, string? existingDetail = null)
    {
        if (!string.IsNullOrWhiteSpace(existingDetail))
            return existingDetail!;
        if (string.IsNullOrWhiteSpace(code))
            return "Неизвестная ошибка нативного ядра.";

        return code switch
        {
            FhLicenseErrorCodes.Required => "Для построения 3D-модели в Revit требуется активированная лицензия SmartCon Тёплый пол.",
            FhLicenseErrorCodes.InvalidFormat => "Неверный формат ключа лицензии. Убедитесь, что строка целиком скопирована и начинается с SC-LIC-.",
            FhLicenseErrorCodes.InvalidSignature => "Цифровая подпись ключа лицензии не прошла проверку.",
            FhLicenseErrorCodes.InvalidHwid => "Лицензия выдана для другого компьютера (не совпадает HWID).",
            FhLicenseErrorCodes.InvalidProduct => "Ключ предназначен для другого продукта и не подходит для SmartCon Тёплый пол.",
            FhLicenseErrorCodes.Expired => "Срок действия лицензии истёк. Запросите продление ключа.",
            FhLicenseErrorCodes.ClockRollback => "Обнаружен откат системных часов более чем на 24 ч или повреждён файл штампа времени.",
            FhLicenseErrorCodes.IntegrityError => "Повреждён файл нативного модуля agk_fh_core.dll. Переустановите официальную сборку SmartCon.",
            "LICENSE_CLEAR_ERROR" => "Не удалось удалить файл лицензии с диска.",
            "NULL_POINTER" => "Передан пустой указатель во входные данные ядра.",
            "INVALID_UTF8" => "Входная строка содержит некорректную кодировку UTF-8.",
            "INVALID_JSON" => "Некорректный JSON-контракт запроса к ядру.",
            "INVALID_INPUT" => "Во входных данных обнаружены некорректные числовые значения (NaN или бесконечность).",
            "PAYLOAD_TOO_LARGE" => "Размер входных данных этажа превышает защитный лимит ядра (32 МБ). Уменьшите количество помещений или детализацию контуров.",
            "LIMIT_EXCEEDED" => "Превышены защитные лимиты ядра (макс. 512 помещений, 1024 двери, 16384 вершины контура, 1024 препятствия, 128 итераций). Разделите этаж на зоны.",
            "EMPTY_NATIVE_RESPONSE" => "Нативное ядро вернуло пустой ответ.",
            "NUL_IN_OUTPUT" => "Ответ нативного ядра содержит недопустимый нулевой символ.",
            "SERIALIZE_ERROR" => "Ошибка сериализации ответа нативного ядра.",
            "CANCELLED" => "Расчёт отменён.",
            "INTERNAL_PANIC" => "Непредвиденная внутренняя ошибка внутри расчётного ядра.",
            "UNKNOWN_OP" => "Неподдерживаемый код операции (проверьте совместимость версии agk_fh_core.dll).",
            "PREPARE_CONFIG_INVALID" => "Нарушена криптографическая целостность конфигурации Revit-адаптера.",
            "PREPARE_FLOOR_INVALID" => "Этаж не прошёл независимую проверку геометрии перед сборкой Revit.",
            "PREPARE_LOCAL_CONNECTORS" => "Обнаружены неверные коннекторы в местных контурах.",
            "PREPARE_ROOM_MISSING" => "Помещение не найдено в результатах маршрутизации этажа.",
            "PREPARE_CIRCUIT_RANGE" => "Индекс контура выходит за допустимые пределы помещения.",
            "PREPARE_PARAMS_MISSING" => "Не найдены параметры помещения в графе этажа.",
            "PREPARE_EMPTY_RUN" => "Сформирована пустая горизонтальная цепь контура.",
            "PREPARE_EMPTY_CIRCUIT" => "Пустой контур при разнесении слоёв.",
            "PREPARE_FIRST_NOT_LINE" or "PREPARE_LAST_NOT_LINE" => "Крайний примитив контура должен быть прямым участком трубы.",
            "PREPARE_MISSING_RISE" or "PREPARE_MISSING_LOWER" => "Отсутствуют точки вертикального перехода между слоями.",
            "PREPARE_ZERO_RISE_RUN" => "Нулевая длина пролёта вертикального перехода.",
            "PREPARE_RISE_MISALIGNED" => "Трубы не соосны с вертикальной плоскостью перехода.",
            "PREPARE_VERTICAL_DUAL_ELBOW_FAILED" => "Невозможно построить вертикальный 3D-переход DualElbow в допусках Revit (θ∈[12°,88°], прямая вставка ≥ 12 мм).",
            "PREPARE_VERTICAL_RUN_MISMATCH" or "PREPARE_VERTICAL_BRIDGE_MISMATCH" => "Рассогласование пролёта вертикального 3D-перехода DualElbow.",
            "PREPARE_VERTICAL_SLOT_FAILED" => "Не распознан вертикальный переход уровней.",
            _ => code!
        };
    }

    /// <summary>Возвращает понятное русское описание для диагностического сообщения ядра.</summary>
    public static string LocalizeDiagnostic(FhDiagnostic diag)
    {
        if (!string.IsNullOrWhiteSpace(diag.Message))
            return diag.Message;

        var ru = CultureInfo.GetCultureInfo("ru-RU");

        // Особое форматирование площади кармана в м² для CORRIDOR_POCKET_HEATED_BY_TRANSITS (FM-05B).
        if (string.Equals(diag.Code, "CORRIDOR_POCKET_HEATED_BY_TRANSITS", StringComparison.Ordinal))
        {
            return diag.MeasuredValue.HasValue
                ? string.Format(
                    ru,
                    "Карман проходного помещения площадью {0:F2} м² отрезан магистралью и обогревается распущенными транзитными трубами.",
                    diag.MeasuredValue.Value)
                : "Карман проходного помещения отрезан магистралью и обогревается распущенными транзитными трубами.";
        }

        var suffix = FormatMeasuredLimit(diag.MeasuredValue, diag.LimitValue, ru);

        var baseText = diag.Code switch
        {
            "CORRIDOR_CHOKE_OVERFLOW" => "Не хватает ширины створа/прохода на выходе из коллектора для всех труб — перенесите коллектор, добавьте второй коллектор или включите проход сквозь стену.",
            "PORTAL_SPAN_TOO_NARROW" => "Ширина дверного проёма недостаточна для пучка труб — включите «Проход сквозь стену», уменьшите число контуров или измените шаг.",
            "COLLECTOR_CAPACITY_EXCEEDED" => "Превышен физический лимит выходов коллектора — добавьте второй шкаф или увеличьте число выходов.",
            "COLLECTOR_RECOMMENDED_CIRCUITS_EXCEEDED" => "На коллекторе более 12 контуров — рекомендуется добавить второй шкаф.",
            "COLLECTOR_REASSIGNED" => "Пограничное помещение автоматически перераспределено между коллекторами для разгрузки.",
            "COLLECTOR_BLOCKS_DOOR" => "Коллекторный шкаф перекрывает прямой подход к дверному проёму.",
            "COLLECTOR_IN_DOOR" => "Точка размещения коллектора попала внутрь дверного проёма.",
            "COLLECTOR_OBSTRUCTED" => "Коллектор пересекает стену, монолитную колонну или не имеет свободного выхода.",
            "COLLECTOR_UNUSED" => "У одного из коллекторов нет закреплённых отапливаемых помещений.",
            "INVALID_COLLECTOR" => "Некорректное расположение или направление коллектора (стеновой коллектор должен быть направлен внутрь помещения).",
            "INVALID_FLOOR" => "Некорректные параметры этажа, коллекторов или отсутствуют отапливаемые помещения.",
            "INVALID_FLOOR_LAYER" => "Недостаточный разнос слоёв (ElevationShiftMm) для безопасного вертикального перехода.",
            "INVALID_FLOOR_PORTAL" => "Некорректный дверной проём или створ коллектора относительно стен помещения.",
            "INVALID_FLOOR_ROOM" => "Неверные границы или параметры одного из помещений этажа.",
            "NON_ORTHOGONAL_PORTAL" => "Для подключения требуется корректный створ на стене помещения.",
            "FLOOR_DISCONNECTED" => "Не найден проход через двери к части отапливаемых помещений.",
            "FLOOR_ROOM_OVERLAP" => "Обнаружено геометрическое перекрытие границ помещений этажа.",
            "FLOOR_ROOM_UNROUTABLE" => "Не удалось состыковать контуры помещения во входном створе.",
            "FLOOR_TRANSIT_CLEARANCE" => "Недостаточно места для развязки транзитных труб с соблюдением межтрубного зазора.",
            "FLOOR_RISER_NO_ROOM" => "Недостаточно прямого участка у двери для вертикального подъёма труб между слоями.",
            "FLOOR_BEND_NO_ROOM" => "Недостаточно плеча поворота транзитного пучка в проходной зоне.",
            "FLOOR_CIRCUIT_LIMIT" => "Требуемое число контуров превышает допустимый предел (120).",
            "FLOOR_BALANCE_CYCLE" => "Расчёт балансировки длин подводок попал в цикл — сдвиньте коллектор или измените шаг трубы.",
            "FLOOR_BALANCE_LIMIT" => "Не достигнута сходимость балансировки за отведённое число итераций.",
            "FLOOR_ROOM_BALANCE" or "LENGTH_BALANCE_EXCEEDED" => "Разброс длин контуров превышает целевой допуск — выровняйте расходы расходомерами на коллекторе.",
            "FLOOR_VERIFICATION_FAILED" => "Обнаружены геометрические нарушения при независимой проверке этажа.",
            "CORRIDOR_HEAT_DISCONNECTED" => "В однослойном режиме транзиты разделили проходное помещение на несвязанные зоны — переключитесь на 2 слоя или сместите коллектор.",
            "CORRIDOR_HEAT_INSUFFICIENT" => "Транзитных труб недостаточно для полноценного обогрева проходного помещения — включите для него собственный контур.",
            "PORT_ORDER_CONFLICT" => "Нарушена парность или порядок портов подачи/обратки на гребёнке.",
            "TRANSIT_EXCEEDS_LOOP_LIMIT" => "Длина подводок от коллектора исчерпала допустимый лимит длины контура.",
            "RING_FLOW_SPLIT" or "F_RING_SPLIT" => "Поток труб в кольцевом коридоре автоматически разделён между двумя дверями без сверления стен.",
            "RING_ALT_SPANNING_TREE" or "F_ALT_TREE" => "В обход узкой двери выбран альтернативный кольцевой маршрут по коридору без проколов стен.",
            "SPLIT_BUNDLE_MULTI_PORTAL" or "F_SPLIT_FEED" => "Помещение запитано двухпоточной подачей через несколько проёмов/простенков для соблюдения пропускной способности.",
            "SPLIT_ORIENTATION_FALLBACK" => "Заданная ориентация деформационных швов невозможна без нарушений — ядро автоматически выбрало допустимую ориентацию.",
            "HOMOTOPY_SPAN_TOO_NARROW" or "H_SPAN" => "Критическое сечение или проём физически не вмещает требуемое число труб пучка в одной стяжке.",
            "CABINET_ALTERNATE_WINDING" => "Для оптимальной стыковки в створе выбрано альтернативное направление намотки контура.",
            "CABINET_HEAT_SPLIT" => "Для обогрева помещения со шкафом создано несколько независимых карт укладки.",
            "CIRCUIT_LENGTH_EXCEEDS_LIMIT" => "При фиксированном числе контуров длина контура превысила лимит бухты.",
            "ZONE_SPLIT_FALLBACK_SINGLE" => "Авторазбиение на заданное число контуров не найдено — выполнен откат к одному контуру.",
            "ZONE_SPLIT_DISCONNECTED" => "Не удалось разбить помещение на связные подзоны без потери площади.",
            "SPLIT_ROOT_UNREACHABLE" => "Отдельная подзона помещения отрезана от входного створа.",
            "AREA_CONSERVATION_FAILED" => "Нарушено сохранение полезной площади при разбиении помещения.",
            "SUBTREE_DROPPED" => "Часть зоны помещения не удалось обойти контуром (осталась непокрытая область).",
            "COMFORT_LOOP_FALLBACK" => "Для стеснённого помещения построена упрощённая комфортная U-петля.",
            "INVALID_BOUNDARY" => "Некорректный внешний контур помещения (самопересечение или слишком малая площадь).",
            "INVALID_PARAMS" => "Некорректные параметры укладки (шаг, число контуров или эквивалентная длина фитингов).",
            "TIGHT_BEND_MODE" => "Тесный режим гибки относительно шага укладки — применены омега-калачи и усиленные отводы.",
            "ENTRY_SHIFTED_AROUND_COLUMN" => "Вход контура автоматически смещён вдоль стены в обход препятствия.",
            "MICRO_HAIRPIN_SANITIZED" => "В исходном контуре помещения из Revit удалены вырожденные микроусики (< 15 мм).",
            "MICRO_STEP_SANITIZED" => "Сглажены штукатурные микро-уступы на ортогональных стенах.",
            "HOLES_MERGED" => "Пересекающиеся или вплотную примыкающие зоны исключения объединены в единый вырез.",
            "HOLE_INTERSECTS_WALL" => "Зона исключения пересекает стену помещения и автоматически подрезана по контуру.",
            "HOLES_ENCLOSED_ISLAND" => "Зоны исключения образовали замкнутое кольцо вокруг изолированного островка — островок исключён из раскладки.",
            "WARM_BAND_DEADEND_TIGHT" => "Ширина пристенной тёплой полосы адаптирована под минимальный радиус разворота.",
            "REFLEX_CORNER_CLAMPED" => "Сдвиг вогнутого угла ограничен для сохранения клиренса труб.",
            "ASYMMETRIC_DROP_FALLBACK" => "Нет места под симметричную омегу — применён асимметричный разворот.",
            "OMEGA_NO_CLEARANCE" => "Разворот не вмещается без нарушения зазора до стены или соседней ветки.",
            "RADIUS_VIOLATION" => "Недостаточно места для выдерживания минимального радиуса гибки в вершине.",
            "DEGENERATE_SPIKE_REMOVED" => "Удалён вырожденный шип нулевой ширины на трассе.",
            "EXTRA_UTURNS_IN_CIRCUIT" => "В контуре обнаружены дополнительные 180°-развороты.",
            "SPURIOUS_DIAGONAL_SEGMENT" => "В контуре обнаружен паразитный диагональный отрезок.",
            "REVIT_SHORT_CURVE" => "Обнаружен слишком короткий сегмент для построения в Revit.",
            "ACUTE_CORNER_UNREACHABLE" => "Острый угол помещения физически недостижим для заданного радиуса гибки.",
            "NARROW_NICHE" or "NARROW_NICHE_UNREACHABLE" => "Узкая ниша меньше минимального диаметра разворота трубы.",
            "FOREIGN_CHANNEL_ISOLATED_POCKET" => "Изолированный пристенный карман за транзитным каналом в однослойном режиме.",
            "HOLE_UNREACHABLE" => "Не удалось проложить разрез обхода к внутреннему препятствию.",
            "NO_RINGS" => "Для зоны не удалось построить ни одного рабочего витка укладки.",
            "PAYLOAD_TOO_LARGE" => "Размер входных данных этажа превышает защитный лимит ядра (32 МБ).",
            "LIMIT_EXCEEDED" => "Превышены защитные лимиты ядра по числу помещений, дверей или вершин.",
            _ => diag.Code
        };

        return string.IsNullOrEmpty(suffix) ? baseText : baseText + " (" + suffix + ")";
    }

    /// <summary>Возвращает понятное русское описание замечания аудитора сборки Revit.</summary>
    public static string LocalizeAssemblyIssue(FhRevitAssemblyIssue issue)
    {
        if (!string.IsNullOrWhiteSpace(issue.Message))
            return issue.Message;

        var prefix = issue.CircuitIndex >= 0 ? "C" + issue.CircuitIndex + ": " : string.Empty;
        var text = issue.Code switch
        {
            "EMPTY_CIRCUIT" => "Контур не содержит примитивов.",
            "ARC_RADIUS_VIOLATION" => "Дуга имеет радиус ниже допустимого минимума R_min.",
            "CHAIN_GAP" => "Обнаружен разрыв цепочки примитивов.",
            "CHAIN_TANGENT_KINK" => "Обнаружен C1-излом касательных на стыке примитивов.",
            "PIPE_BELOW_SHORT_CURVE_TOLERANCE" => "Длина прямой трубы меньше допуска Revit ShortCurveTolerance.",
            "PIPE_BELOW_REVIT_MIN_2_54MM" => "Длина прямой трубы меньше минимума Pipe.Create (2.54 мм).",
            "PIPE_TIGHT_BETWEEN_FITTINGS" => "Короткий прямой участок между соседними фитингами.",
            "ELBOW_MICRO_ANGLE" => "Отвод с микро-углом (< 2°).",
            "ELBOW_ANGLE_EXCEEDS_90" => "Угол отвода превышает предел штатного NewElbowFitting (90°).",
            "DIRECT_ARC_TO_ARC_JOINT" => "Две дуги соприкасаются напрямую без прямой трубы.",
            "ELBOW_TANGENT_MISALIGNED" => "Касательная отвода расходится с примыкающими трубами.",
            "ELBOW_MISSING_VIRTUAL_CORNER" => "У отвода отсутствует точка пересечения осей VirtualCorner.",
            "ELBOW_VIRTUAL_CORNER_MISALIGNED" => "Лучи труб не сходятся точно в VirtualCorner.",
            "FLEX_ASYMMETRIC_DROP" => "Асимметричный разворот не подходит для плоского U-семейства.",
            "UTURN_NON_STANDARD_SPAN" => "Нестандартный шаг U-калача.",
            "UTURN_MISSING_STRAIGHT_PIPE" => "К U-калачу не примыкает прямая труба.",
            "SBEND_MISSING_STRAIGHT_PIPE" or "SBEND_FITTING_TO_FITTING" => "S-утка не имеет примыкающей прямой трубы.",
            "ORPHAN_SPECIAL_ARC" or "ORPHAN_SBEND_ARC" => "Специальная дуга не попала ни в один слот семейства.",
            _ => issue.Code
        };
        return prefix + text;
    }

    /// <summary>Локализует все пустые тексты диагностик и рекомендаций советника внутри <see cref="FhFloorLayoutResult"/>.</summary>
    public static FhFloorLayoutResult LocalizeFloorResult(FhFloorLayoutResult result)
    {
        var changed = false;
        IReadOnlyList<FhDiagnostic> localizedDiags = result.Diagnostics;
        if (result.Diagnostics.Count > 0)
        {
            var list = new List<FhDiagnostic>(result.Diagnostics.Count);
            for (var i = 0; i < result.Diagnostics.Count; i++)
            {
                var d = result.Diagnostics[i];
                if (string.IsNullOrWhiteSpace(d.Message))
                {
                    list.Add(d with { Message = LocalizeDiagnostic(d) });
                    changed = true;
                }
                else
                {
                    list.Add(d);
                }
            }
            if (changed)
                localizedDiags = list;
        }

        var localizedAdvice = LocalizeBalanceAdvice(result.BalanceAdvice);
        if (!ReferenceEquals(localizedAdvice, result.BalanceAdvice))
            changed = true;

        return changed
            ? result with { Diagnostics = localizedDiags, BalanceAdvice = localizedAdvice }
            : result;
    }

    /// <summary>
    /// Формирует понятные русские пояснения для всех рекомендаций советника балансировки (<c>CORE-06</c>).
    /// В релизной <c>stealth-strings</c> DLL поле <c>Reason</c> может приходить пустым — текст строится детерминированно
    /// из численных полей и опционального словаря читаемых имён помещений <paramref name="roomNamesById"/>.
    /// </summary>
    public static FhFloorBalanceAdvice? LocalizeBalanceAdvice(
        FhFloorBalanceAdvice? advice,
        IReadOnlyDictionary<string, string>? roomNamesById = null,
        IReadOnlyDictionary<string, string>? collectorNamesById = null)
    {
        if (advice is null || advice.Suggestions.Count == 0)
            return advice;

        var ru = CultureInfo.GetCultureInfo("ru-RU");
        var list = new List<FhFloorBalanceSuggestion>(advice.Suggestions.Count);
        var changed = false;

        for (var i = 0; i < advice.Suggestions.Count; i++)
        {
            var s = advice.Suggestions[i];
            // При передаче словаря читаемых имён комнат или коллекторов пересобираем текст,
            // чтобы заменить технические идентификаторы на названия для интерфейса.
            if (roomNamesById is null && collectorNamesById is null && !string.IsNullOrWhiteSpace(s.Reason))
            {
                list.Add(s);
                continue;
            }

            var roomName = ResolveLabel(roomNamesById, s.RoomId);
            var targetRoomName = string.IsNullOrWhiteSpace(s.TargetRoomId)
                ? string.Empty
                : ResolveLabel(roomNamesById, s.TargetRoomId!);
            var colName = ResolveLabel(collectorNamesById, s.CollectorId);
            var targetColName = string.IsNullOrWhiteSpace(s.TargetCollectorId)
                ? string.Empty
                : ResolveLabel(collectorNamesById, s.TargetCollectorId!);

            var reason = FormatBalanceSuggestionReason(s, roomName, targetRoomName, colName, targetColName, ru);
            if (!string.Equals(reason, s.Reason, StringComparison.Ordinal))
            {
                list.Add(s with { Reason = reason });
                changed = true;
            }
            else
            {
                list.Add(s);
            }
        }

        return changed ? advice with { Suggestions = list } : advice;
    }

    /// <summary>Возвращает читаемое имя элемента по ключу из словаря либо исходный ключ при отсутствии сопоставления.</summary>
    private static string ResolveLabel(IReadOnlyDictionary<string, string>? map, string key) =>
        map is not null && map.TryGetValue(key, out var name) && !string.IsNullOrWhiteSpace(name) ? name : key;

    /// <summary>Формирует локализованный русский текст инженерной рекомендации советника балансировки (<c>CORE-06</c>).</summary>
    private static string FormatBalanceSuggestionReason(
        FhFloorBalanceSuggestion s,
        string roomName,
        string targetRoomName,
        string colName,
        string targetColName,
        CultureInfo ru)
    {
        var curr = s.CurrentLengthM.ToString("F1", ru);
        var med = s.CollectorMedianLengthM.ToString("F1", ru);
        var gain = s.EstimatedSpreadReductionPct.ToString("F1", ru);
        var est = s.EstimatedNewLengthM.HasValue ? s.EstimatedNewLengthM.Value.ToString("F1", ru) : null;

        return s.Kind switch
        {
            FhFloorBalanceSuggestionKind.MergeWithAdjacentRoom => est is not null
                ? $"Объединить малый контур «{roomName}» ({curr} м) со смежным помещением «{targetRoomName}» в единый контур ~{est} м (медиана {med} м, разброс −{gain}%)"
                : $"Объединить малый контур «{roomName}» ({curr} м) со смежным помещением «{targetRoomName}» (медиана {med} м, разброс −{gain}%)",

            FhFloorBalanceSuggestionKind.ReducePitch => s.SuggestedPitchMm.HasValue && est is not null
                ? $"Уменьшить шаг укладки в «{roomName}» до {s.SuggestedPitchMm.Value.ToString("F0", ru)} мм: длина вырастет с {curr} до ~{est} м (медиана {med} м, разброс −{gain}%)"
                : $"Уменьшить шаг укладки в «{roomName}» ({curr} м, медиана {med} м, разброс −{gain}%)",

            FhFloorBalanceSuggestionKind.IncreaseCircuitCount => est is not null
                ? $"Увеличить число контуров в «{roomName}» (+1 контур): длина снизится с {curr} до ~{est} м (медиана {med} м, разброс −{gain}%)"
                : $"Увеличить число контуров в «{roomName}» ({curr} м, медиана {med} м, разброс −{gain}%)",

            FhFloorBalanceSuggestionKind.MoveBoundaryRoomToCollector =>
                $"Перенести пограничное помещение «{roomName}» ({curr} м) с коллектора {colName} на {targetColName} (разброс −{gain}%)",

            _ => $"Сбалансировать помещение «{roomName}» ({curr} м, медиана {med} м, разброс −{gain}%)"
        };
    }

    /// <summary>Локализует все пустые тексты диагностик внутри <see cref="FhRoomLayoutResult"/>.</summary>
    public static FhRoomLayoutResult LocalizeRoomResult(FhRoomLayoutResult result)
    {
        if (result.Diagnostics.Count == 0)
            return result;

        var localized = new List<FhDiagnostic>(result.Diagnostics.Count);
        var changed = false;
        for (var i = 0; i < result.Diagnostics.Count; i++)
        {
            var d = result.Diagnostics[i];
            if (string.IsNullOrWhiteSpace(d.Message))
            {
                localized.Add(d with { Message = LocalizeDiagnostic(d) });
                changed = true;
            }
            else
            {
                localized.Add(d);
            }
        }
        return changed ? result with { Diagnostics = localized } : result;
    }

    /// <summary>Локализует пустые тексты замечаний аудита внутри <see cref="FhRevitFloorPlan"/>.</summary>
    public static FhRevitFloorPlan LocalizeRevitFloorPlan(FhRevitFloorPlan plan)
    {
        var h = LocalizeReport(plan.Horizontal);
        var v = plan.Vertical is not null ? LocalizeReport(plan.Vertical) : null;
        if (ReferenceEquals(h, plan.Horizontal) && ReferenceEquals(v, plan.Vertical))
            return plan;
        return plan with { Horizontal = h, Vertical = v };
    }

    private static FhRevitAssemblyReport LocalizeReport(FhRevitAssemblyReport report)
    {
        if (report.Issues.Count == 0)
            return report;

        var list = new List<FhRevitAssemblyIssue>(report.Issues.Count);
        var changed = false;
        for (var i = 0; i < report.Issues.Count; i++)
        {
            var item = report.Issues[i];
            if (string.IsNullOrWhiteSpace(item.Message))
            {
                list.Add(item with { Message = LocalizeAssemblyIssue(item) });
                changed = true;
            }
            else
            {
                list.Add(item);
            }
        }
        return changed ? report with { Issues = list } : report;
    }

    private static string FormatMeasuredLimit(double? measured, double? limit, CultureInfo culture)
    {
        if (measured.HasValue && limit.HasValue)
            return "факт: " + measured.Value.ToString("0.##", culture) + ", лимит: " + limit.Value.ToString("0.##", culture);
        if (measured.HasValue)
            return "значение: " + measured.Value.ToString("0.##", culture);
        if (limit.HasValue)
            return "лимит: " + limit.Value.ToString("0.##", culture);
        return string.Empty;
    }
}

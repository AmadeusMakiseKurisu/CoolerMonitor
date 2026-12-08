using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoolerMonitor.Models;

namespace CoolerMonitor.Services;

public static class CurveLibraryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    // 加载/迁移失败后本次运行不再写 profiles.json：宁可保存失败，也不能用默认库静默覆盖原文件。
    private static bool _writeBlocked;

    /// <summary>最近一次 LoadFrom 是否失败（原文件保留，程序临时使用内存默认库）。</summary>
    public static bool LastLoadFailed { get; private set; }

    /// <summary>最近一次 LoadFrom 的迁移/失败报告；由主窗口启动时写进程序日志。</summary>
    public static string? LastLoadReport { get; private set; }

    public static CurveLibrary Load() => LoadFrom(SettingsStore.SettingsDirectory);

    public static bool Save(CurveLibrary library) => SaveTo(SettingsStore.SettingsDirectory, library);

    /// <summary>
    /// 高频小改动（学习偏移）用：不重新 Normalize，避免重建槽位/挡位集合打断正在编辑的界面。
    /// 模型属性 setter 已做范围钳制。
    /// </summary>
    public static bool SaveLight(CurveLibrary library) => Write(SettingsStore.SettingsDirectory, library);

    /// <summary>
    /// 从指定目录读取曲线库：
    /// v1/v2/v3 先备份原始文件再迁移到 v4；迁移成功后落盘并写迁移日志。
    /// 迁移/解析失败时保留原文件、标记写入受阻并返回内存默认库——不静默写回默认配置。
    /// </summary>
    public static CurveLibrary LoadFrom(string directory)
    {
        LastLoadFailed = false;
        LastLoadReport = null;
        _writeBlocked = false;

        string path = Path.Combine(directory, "profiles.json");
        if (!File.Exists(path))
        {
            // 首次运行：没有旧文件可保留，正常创建默认库
            CurveLibrary firstRun = CurveLibrary.CreateDefault();
            SaveTo(directory, firstRun);
            return firstRun;
        }

        try
        {
            string json = File.ReadAllText(path);
            if (!TryReadVersion(json, out int version))
            {
                return FailLoad(directory, "无法识别 profiles.json 的版本，已保留原文件");
            }

            if (version > CurveLibrary.CurrentVersion)
            {
                return FailLoad(
                    directory,
                    $"profiles.json 版本 {version} 高于程序支持的 {CurveLibrary.CurrentVersion}，已保留原文件");
            }

            string? report = null;
            CurveLibrary? library;
            if (version < CurveLibrary.CurrentVersion)
            {
                // 先备份原始文件，再迁移；即使后续解析失败也不会丢数据。
                string backupName = version <= 1
                    ? "profiles.v1.bak.json"
                    : version == 2
                        ? "profiles.v2.bak.json"
                        : "profiles.v3.bak.json";
                if (!BackUp(directory, backupName))
                {
                    // 备份失败时不能迁移：否则原 v3 文件会被 v4 覆盖且没有回滚副本
                    return FailLoad(directory, $"profiles.json 迁移前备份 {backupName} 失败，已保留原文件");
                }

                if (version <= 1)
                {
                    library = DeserializeLegacy(json);
                    report = $"profiles.json v1→v4 迁移完成（备份 {backupName}）；旧学习偏移丢弃，所有基础学习状态从 0 开始";
                }
                else if (version == 2)
                {
                    string migratedJson = MigrateV2ToV4(json, out string detail);
                    library = JsonSerializer.Deserialize<CurveLibrary>(migratedJson, JsonOptions);
                    report = $"profiles.json v2→v4 迁移完成（备份 {backupName}）：{detail}";
                }
                else
                {
                    // v3 → v4：显式处理，不再把 v3 送进 v2→v3 的占空比换算分支
                    string migratedJson = MigrateV3ToV4(json, out string detail);
                    library = JsonSerializer.Deserialize<CurveLibrary>(migratedJson, JsonOptions);
                    report = $"profiles.json v3→v4 迁移完成（备份 {backupName}）：{detail}";
                }

                if (library is null)
                {
                    return FailLoad(directory, $"profiles.json v{version} 迁移解析失败，已保留原文件");
                }

                library.Normalize();
                if (library.Profiles.Count == 0)
                {
                    return FailLoad(directory, $"profiles.json v{version} 迁移后没有可用曲线，已保留原文件");
                }

                if (!SaveTo(directory, library))
                {
                    report += "；迁移结果写回失败，原文件仍保留";
                }
            }
            else
            {
                library = JsonSerializer.Deserialize<CurveLibrary>(json, JsonOptions);
                if (library is null)
                {
                    return FailLoad(directory, "profiles.json 解析失败，已保留原文件");
                }

                library.Normalize();
            }

            LastLoadReport = report;
            if (!string.IsNullOrWhiteSpace(report))
            {
                AppendMigrationLog(directory, report);
            }

            return library;
        }
        catch (Exception ex)
        {
            return FailLoad(directory, $"profiles.json 读取/迁移异常：{ex.Message}，已保留原文件");
        }
    }

    /// <summary>迁移/解析失败：备份损坏文件、写日志、返回内存默认库，但不写回 profiles.json。</summary>
    private static CurveLibrary FailLoad(string directory, string message)
    {
        _writeBlocked = true;
        LastLoadFailed = true;
        LastLoadReport = message;
        TryBackUpCorrupt(directory);
        AppendMigrationLog(directory, message);
        return CurveLibrary.CreateDefault();
    }

    private static void TryBackUpCorrupt(string directory)
    {
        BackUp(directory, "profiles.corrupt.bak.json");
    }

    /// <summary>备份原文件；没有原文件也算成功，复制失败返回 false（迁移必须据此中止）。</summary>
    private static bool BackUp(string directory, string backupName)
    {
        try
        {
            string path = Path.Combine(directory, "profiles.json");
            string backup = Path.Combine(directory, backupName);
            if (!File.Exists(path))
            {
                return true;
            }

            File.Copy(path, backup, overwrite: true);
            return true;
        }
        catch
        {
            // 备份失败时原文件仍在；由调用方决定是否继续
            return false;
        }
    }

    /// <summary>迁移日志：profiles.migration.log，追加写；写失败不影响启动。</summary>
    private static void AppendMigrationLog(string directory, string message)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "profiles.migration.log");
            File.AppendAllText(
                path,
                string.Create(CultureInfo.InvariantCulture, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}"));
        }
        catch
        {
            // 日志失败只丢日志，不影响数据
        }
    }

    public static bool SaveTo(string directory, CurveLibrary library)
    {
        try
        {
            library.Normalize();
        }
        catch
        {
            // 归一化失败不阻断落盘
        }

        return Write(directory, library);
    }

    private static bool Write(string directory, CurveLibrary library)
    {
        // 加载/迁移失败后原文件必须保留：本次运行拒绝任何写回，避免默认库把用户数据覆盖掉
        if (_writeBlocked)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "profiles.json");
            string tempPath = path + ".tmp";
            string json = JsonSerializer.Serialize(library, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch
        {
            // 磁盘异常不打断运行，由调用方提示失败
            return false;
        }
    }

    /// <summary>v2→v4：先把 v2 的 RPM 换算成占空比，再按 v3→v4 的规则收敛配置。</summary>
    private static string MigrateV2ToV4(string json, out string report)
    {
        string converted = MigrateV2PointsToDuty(json);
        string migrated = MigrateV3ToV4(converted, out string detail);
        report = "RPM→占空比换算完成；" + detail;
        return migrated;
    }

    /// <summary>
    /// v3→v4 的显式收敛：
    /// 1) 备份由调用方完成（profiles.v3.bak.json）；
    /// 2) 删除每个时间表的完整 SmartConfig，SmartEnabled 统一重置为 Inherit（不保留旧开关）；
    /// 3) 丢弃全局/时段学习偏移，LearningStates 从空开始；
    /// 4) 挡位补稳定 Id：legacy-gear-{No}；
    /// 5) 写入空的 BaseOverrides / LearningStates 分区。
    /// 报告里记录丢弃的偏移值和被重置的时段数，便于迁移后核对。
    /// </summary>
    private static string MigrateV3ToV4(string json, out string report)
    {
        JsonNode? parsed = JsonNode.Parse(json);
        if (parsed is not JsonObject root)
        {
            report = "无法解析配置结构，未做字段转换";
            return json;
        }

        root["Version"] = CurveLibrary.CurrentVersion;

        var droppedOffsets = new List<double>();
        JsonObject? smart = GetObject(root, "Smart");
        if (smart is not null)
        {
            double? globalOffset = TryGetNodeDouble(smart, "LearningOffsetPercent");
            if (globalOffset.HasValue && Math.Abs(globalOffset.Value) > 0.0001)
            {
                droppedOffsets.Add(globalOffset.Value);
            }

            RemoveProperty(smart, "LearningOffsetPercent");
        }

        int scheduleCount = 0;
        int removedConfigs = 0;
        int removedSwitches = 0;
        if (GetArray(root, "Schedules") is JsonArray schedules)
        {
            foreach (JsonNode? node in schedules)
            {
                if (node is not JsonObject entry)
                {
                    continue;
                }

                scheduleCount++;
                if (GetObject(entry, "SmartConfig") is JsonObject legacyConfig)
                {
                    double? scheduleOffset = TryGetNodeDouble(legacyConfig, "LearningOffsetPercent");
                    if (scheduleOffset.HasValue && Math.Abs(scheduleOffset.Value) > 0.0001)
                    {
                        droppedOffsets.Add(scheduleOffset.Value);
                    }

                    removedConfigs++;
                }

                RemoveProperty(entry, "SmartConfig");
                if (RemoveProperty(entry, "SmartEnabled"))
                {
                    removedSwitches++;
                }

                // 已确认方案 B：旧时间表智能开关全部重置为“继承”，不保留原来的开/关
                entry["SmartMode"] = (int)ScheduleSmartMode.Inherit;
            }
        }

        int generatedGearIds = 0;
        if (GetArray(root, "Gears") is JsonArray gears)
        {
            int index = 0;
            foreach (JsonNode? node in gears)
            {
                index++;
                if (node is not JsonObject gear)
                {
                    continue;
                }

                string? id = GetStringNode(gear, "Id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    int no = TryGetNodeInt(gear, "No") ?? index;
                    gear["Id"] = $"legacy-gear-{no.ToString(CultureInfo.InvariantCulture)}";
                    generatedGearIds++;
                }
            }
        }

        // v4 的新分区：迁移后所有基础学习状态从 0 开始（空集合），没有基础覆盖
        root["BaseOverrides"] = new JsonArray();
        root["LearningStates"] = new JsonArray();

        string offsetText = droppedOffsets.Count == 0
            ? "旧学习偏移均为 0，无需丢弃"
            : $"丢弃旧学习偏移 {string.Join("、", droppedOffsets.Select(v => v.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture)))}（所有基础从 0 开始）";
        report = $"删除时间表 SmartConfig {removedConfigs} 份；时间表 {scheduleCount} 条智能三态重置为继承（移除旧开关 {removedSwitches} 个）；{offsetText}；生成 GEAR Id {generatedGearIds} 个";
        return root.ToJsonString();
    }

    /// <summary>v2 曲线/挡位存 RPM；v3 起存占空比，迁移时做一次换算并保留原文件。</summary>
    private static string MigrateV2PointsToDuty(string json)
    {
        JsonNode? root = JsonNode.Parse(json);
        if (root is not JsonObject rootObject)
        {
            return json;
        }

        if (GetArray(rootObject, "Profiles") is JsonArray profiles)
        {
            foreach (JsonNode? profileNode in profiles)
            {
                if (profileNode is not JsonObject profile ||
                    GetArray(profile, "Points") is not JsonArray points)
                {
                    continue;
                }

                foreach (JsonNode? pointNode in points)
                {
                    if (pointNode is not JsonObject point)
                    {
                        continue;
                    }

                    int? rpm = TryGetNodeInt(point, "Rpm");
                    if (rpm.HasValue)
                    {
                        point["DutyPercent"] = FanCurve.RpmToDuty(rpm.Value);
                        point.Remove("Rpm");
                    }
                }
            }
        }

        if (GetArray(rootObject, "Gears") is JsonArray gears)
        {
            foreach (JsonNode? gearNode in gears)
            {
                if (gearNode is not JsonObject gear)
                {
                    continue;
                }

                int? rpm = TryGetNodeInt(gear, "Rpm");
                if (rpm.HasValue)
                {
                    gear["DutyPercent"] = FanCurve.RpmToDuty(rpm.Value);
                    gear.Remove("Rpm");
                }
            }
        }

        return rootObject.ToJsonString();
    }

    private static JsonObject? GetObject(JsonObject obj, string name)
    {
        foreach ((string key, JsonNode? value) in obj)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && value is JsonObject child)
            {
                return child;
            }
        }

        return null;
    }

    private static JsonArray? GetArray(JsonObject obj, string name)
    {
        foreach ((string key, JsonNode? value) in obj)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && value is JsonArray child)
            {
                return child;
            }
        }

        return null;
    }

    private static bool RemoveProperty(JsonObject obj, string name)
    {
        var keys = obj.Select(pair => pair.Key)
            .Where(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        bool removed = false;
        foreach (string key in keys)
        {
            obj.Remove(key);
            removed = true;
        }

        return removed;
    }

    private static string? GetStringNode(JsonObject obj, string name)
    {
        foreach ((string key, JsonNode? value) in obj)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && value is not null)
            {
                try
                {
                    return value.GetValue<string>();
                }
                catch
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static int? TryGetNodeInt(JsonObject obj, string name)
    {
        foreach ((string key, JsonNode? value) in obj)
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase) ||
                value is null)
            {
                continue;
            }

            try
            {
                return value.GetValue<int>();
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static double? TryGetNodeDouble(JsonObject obj, string name)
    {
        foreach ((string key, JsonNode? value) in obj)
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase) ||
                value is null)
            {
                continue;
            }

            try
            {
                return value.GetValue<double>();
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>读取 Version；没有 Version 键按 v1 处理，JSON 非法/类型不对返回 false（不覆盖原文件）。</summary>
    private static bool TryReadVersion(string json, out int version)
    {
        version = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetProperty(doc.RootElement, "Version", out JsonElement versionElement))
            {
                version = 1;
                return true;
            }

            if (versionElement.ValueKind == JsonValueKind.Number &&
                versionElement.TryGetInt32(out int value))
            {
                version = value;
                return true;
            }

            return false;
        }
        catch
        {
            // 非法 JSON：交给调用方按失败处理，保留原文件
            return false;
        }
    }

    /// <summary>按 v1 结构读取：Points 里是 TemperatureC + DutyPercent。</summary>
    private static CurveLibrary? DeserializeLegacy(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(root, "Profiles", out JsonElement profilesElement) ||
            profilesElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var library = new CurveLibrary { Version = CurveLibrary.CurrentVersion };
        foreach (JsonElement profileElement in profilesElement.EnumerateArray())
        {
            string id = GetString(profileElement, "Id") ?? Guid.NewGuid().ToString("N");
            string name = GetString(profileElement, "Name") ?? "CURVE";
            var points = new List<FanCurvePoint>();

            if (TryGetProperty(profileElement, "Points", out JsonElement pointsElement) &&
                pointsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement pointElement in pointsElement.EnumerateArray())
                {
                    int temperature = GetInt(pointElement, "TemperatureC", 0);
                    int rpm = TryGetProperty(pointElement, "Rpm", out _)
                        ? GetInt(pointElement, "Rpm", 0)
                        : FanCurve.DutyToRpm(GetInt(pointElement, "DutyPercent", 0));
                    points.Add(new FanCurvePoint(temperature, rpm));
                }
            }

            library.Profiles.Add(new CurveProfile { Id = id, Name = name, Points = points });
        }

        if (library.Profiles.Count == 0)
        {
            return null;
        }

        if (TryGetProperty(root, "Slots", out JsonElement slotsElement) &&
            slotsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement slotElement in slotsElement.EnumerateArray())
            {
                string profileId = GetString(slotElement, "ProfileId") ?? string.Empty;
                string name = GetString(slotElement, "Name") ?? string.Empty;
                library.Slots.Add(new SlotAssignment(profileId, name));
            }
        }

        return library;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string name)
    {
        return TryGetProperty(element, name, out JsonElement value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int GetInt(JsonElement element, string name, int fallback)
    {
        return TryGetProperty(element, name, out JsonElement value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out int number)
            ? number
            : fallback;
    }
}

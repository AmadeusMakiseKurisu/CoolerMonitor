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

    public static CurveLibrary Load() => LoadFrom(SettingsStore.SettingsDirectory);

    public static bool Save(CurveLibrary library) => SaveTo(SettingsStore.SettingsDirectory, library);

    /// <summary>
    /// 高频小改动（学习偏移）用：不重新 Normalize，避免重建槽位/挡位集合打断正在编辑的界面。
    /// 模型属性 setter 已做范围钳制。
    /// </summary>
    public static bool SaveLight(CurveLibrary library) => Write(SettingsStore.SettingsDirectory, library);

    /// <summary>
    /// 从指定目录读取曲线库；v1（纯 duty）先备份为 profiles.v1.bak.json，
    /// 再按 FanSpec 的占空比↔RPM 规则迁移到 v2 并落盘。
    /// </summary>
    public static CurveLibrary LoadFrom(string directory)
    {
        string path = Path.Combine(directory, "profiles.json");
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                int version = ReadVersion(json);
                if (version < CurveLibrary.CurrentVersion)
                {
                    // 先备份原始文件，再迁移；即使后续解析失败也不会丢数据。
                    CurveLibrary? migrated;
                    if (version <= 1)
                    {
                        BackUpV1(directory);
                        migrated = DeserializeLegacy(json);
                    }
                    else
                    {
                        BackUpV2(directory);
                        migrated = JsonSerializer.Deserialize<CurveLibrary>(MigrateV2ToV3(json), JsonOptions);
                    }

                    if (migrated is not null)
                    {
                        migrated.Normalize();
                        SaveTo(directory, migrated);
                        return migrated;
                    }
                }
                else
                {
                    CurveLibrary? library = JsonSerializer.Deserialize<CurveLibrary>(json, JsonOptions);
                    if (library is not null)
                    {
                        library.Normalize();
                        return library;
                    }
                }
            }
        }
        catch
        {
            // 曲线库损坏时先保留原始文件，再回退默认库，避免静默覆盖用户数据
            TryBackUpCorrupt(directory);
        }

        CurveLibrary defaults = CurveLibrary.CreateDefault();
        SaveTo(directory, defaults);
        return defaults;
    }

    private static void TryBackUpCorrupt(string directory)
    {
        try
        {
            string path = Path.Combine(directory, "profiles.json");
            if (File.Exists(path))
            {
                File.Copy(path, Path.Combine(directory, "profiles.corrupt.bak.json"), overwrite: true);
            }
        }
        catch
        {
            // 备份失败也不能影响启动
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

    /// <summary>v2 曲线/挡位存 RPM；v3 改存占空比，迁移时做一次换算并保留原文件。</summary>
    private static string MigrateV2ToV3(string json)
    {
        JsonNode? root = JsonNode.Parse(json);
        if (root is not JsonObject rootObject)
        {
            return json;
        }

        rootObject["Version"] = CurveLibrary.CurrentVersion;

        if (rootObject["Profiles"] is JsonArray profiles)
        {
            foreach (JsonNode? profileNode in profiles)
            {
                if (profileNode is not JsonObject profile ||
                    profile["Points"] is not JsonArray points)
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

        if (rootObject["Gears"] is JsonArray gears)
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

    private static void BackUpV2(string directory)
    {
        try
        {
            string path = Path.Combine(directory, "profiles.json");
            string backup = Path.Combine(directory, "profiles.v2.bak.json");
            if (File.Exists(path))
            {
                File.Copy(path, backup, overwrite: true);
            }
        }
        catch
        {
            // 备份失败时仍然尝试迁移
        }
    }

    private static void BackUpV1(string directory)
    {
        try
        {
            string path = Path.Combine(directory, "profiles.json");
            string backup = Path.Combine(directory, "profiles.v1.bak.json");
            if (File.Exists(path))
            {
                File.Copy(path, backup, overwrite: true);
            }
        }
        catch
        {
            // 备份失败时仍然尝试迁移，避免启动被阻断
        }
    }

    private static int ReadVersion(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                TryGetProperty(doc.RootElement, "Version", out JsonElement version) &&
                version.TryGetInt32(out int value))
            {
                return value;
            }
        }
        catch
        {
            // 非法 JSON 交给上层回退默认库
        }

        return 1;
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

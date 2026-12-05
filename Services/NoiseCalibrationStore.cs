using System.IO;
using System.Text.Json;
using CoolerMonitor.Models;

namespace CoolerMonitor.Services;

/// <summary>
/// 噪音校准结果的本机存储（noise-calibration.json）。
/// 刻意与 profiles.json 分开：校准与麦克风/房间绑定，不应随曲线库同步或进入固件。
/// </summary>
public static class NoiseCalibrationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string FilePath => Path.Combine(SettingsStore.SettingsDirectory, "noise-calibration.json");

    public static NoiseCalibrationProfile? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            string json = File.ReadAllText(FilePath);
            NoiseCalibrationProfile? profile =
                JsonSerializer.Deserialize<NoiseCalibrationProfile>(json, JsonOptions);
            if (profile is null)
            {
                return null;
            }

            profile.Normalize();
            return profile.IsUsable ? profile : null;
        }
        catch
        {
            // 文件损坏/权限不足时当作“未校准”，绝不阻塞启动
            return null;
        }
    }

    public static bool Save(NoiseCalibrationProfile profile)
    {
        try
        {
            profile.Normalize();
            Directory.CreateDirectory(SettingsStore.SettingsDirectory);
            string tempPath = FilePath + ".tmp";
            string json = JsonSerializer.Serialize(profile, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, FilePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool Delete()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}

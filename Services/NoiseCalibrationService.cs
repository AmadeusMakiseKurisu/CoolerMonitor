using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CoolerMonitor.Services;

/// <summary>系统里的一个录音设备（WASAPI 活动端点）。</summary>
public sealed record MicrophoneDeviceInfo(string Id, string Name, bool IsDefault)
{
    public string Display => IsDefault ? $"{Name}（默认）" : Name;
}

/// <summary>一次麦克风测量的结果。失败也返回对象，由 UI 显示提示，不抛异常。</summary>
public sealed record NoiseCaptureResult(
    bool Success,
    double Rms,
    double Dbfs,
    bool Silent,
    string Message)
{
    public static NoiseCaptureResult Fail(string message, bool silent = false) =>
        new(false, 0, double.NaN, silent, message);
}

/// <summary>
/// WASAPI 麦克风测量：枚举输入设备、测环境底噪、按档位测相对噪音。
/// 只在本机计算，不依赖设备固件，也不向设备下发任何内容。
/// </summary>
public sealed class NoiseCalibrationService
{
    private const double SilenceRmsThreshold = 1e-7; // 约 -140 dBFS，正常麦克风底噪不会这么低
    private const double MinimumDb = -120;

    /// <summary>枚举活动录音设备；失败时通过 error 返回可读原因，不抛异常。</summary>
    public static IReadOnlyList<MicrophoneDeviceInfo> EnumerateMicrophones(out string? error)
    {
        var devices = new List<MicrophoneDeviceInfo>();
        error = null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = TryGetDefaultId(enumerator);

            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    try
                    {
                        devices.Add(new MicrophoneDeviceInfo(
                            device.ID,
                            string.IsNullOrWhiteSpace(device.FriendlyName) ? "未命名麦克风" : device.FriendlyName,
                            string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
                    }
                    catch
                    {
                        // 单个设备属性读取失败时跳过，不影响其它设备
                    }
                }
            }

            if (devices.Count == 0)
            {
                error = "未检测到可用的麦克风。请确认已插入麦克风，并在“设置 → 隐私 → 麦克风”中允许桌面应用访问。";
            }
        }
        catch (Exception ex)
        {
            devices.Clear();
            error = DescribeException(ex);
        }

        return devices;
    }

    /// <summary>在后台线程测量指定设备的 RMS / dBFS，时长与取消都由调用方控制。</summary>
    public Task<NoiseCaptureResult> CaptureAsync(
        string? deviceId,
        TimeSpan duration,
        CancellationToken ct)
    {
        return Task.Run(() => Capture(deviceId, duration, ct), ct);
    }

    private static NoiseCaptureResult Capture(string? deviceId, TimeSpan duration, CancellationToken ct)
    {
        if (duration < TimeSpan.FromMilliseconds(300))
        {
            duration = TimeSpan.FromMilliseconds(300);
        }

        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        WasapiCapture? capture = null;
        var accumulator = new SampleAccumulator();
        var stopped = new ManualResetEventSlim(false);
        Exception? captureError = null;

        try
        {
            enumerator = new MMDeviceEnumerator();
            device = string.IsNullOrWhiteSpace(deviceId)
                ? GetDefaultDevice(enumerator)
                : enumerator.GetDevice(deviceId);

            capture = new WasapiCapture(device);
            accumulator.Configure(capture.WaveFormat);

            capture.DataAvailable += (_, args) =>
            {
                try
                {
                    accumulator.Add(args.Buffer, args.BytesRecorded);
                }
                catch
                {
                    // 单个缓冲解析失败时忽略，最终由 SampleCount 判定
                }
            };
            capture.RecordingStopped += (_, args) =>
            {
                captureError = args.Exception;
                stopped.Set();
            };

            capture.StartRecording();

            // 丢掉开始录音时的爆音/瞬态
            if (!Wait(ct, TimeSpan.FromMilliseconds(300)))
            {
                return NoiseCaptureResult.Fail("测量已取消");
            }

            accumulator.Reset();

            // 累计测量窗口；取消时立即停止
            if (!Wait(ct, duration))
            {
                return NoiseCaptureResult.Fail("测量已取消");
            }

            capture.StopRecording();
            stopped.Wait(TimeSpan.FromMilliseconds(800));

            if (captureError is not null)
            {
                return NoiseCaptureResult.Fail(DescribeException(captureError));
            }

            if (accumulator.SampleCount == 0)
            {
                return NoiseCaptureResult.Fail("未采集到音频数据。请检查麦克风是否被占用或被系统隐私设置阻止。");
            }

            double rms = accumulator.Rms;
            if (!double.IsFinite(rms) || rms <= SilenceRmsThreshold)
            {
                return NoiseCaptureResult.Fail(
                    "麦克风输入为静音（全 0 采样）。请确认麦克风未静音，并在“设置 → 隐私 → 麦克风”中允许桌面应用访问。",
                    silent: true);
            }

            double dbfs = Math.Max(MinimumDb, 20 * Math.Log10(rms));
            return new NoiseCaptureResult(true, rms, dbfs, false, "测量成功");
        }
        catch (OperationCanceledException)
        {
            return NoiseCaptureResult.Fail("测量已取消");
        }
        catch (Exception ex)
        {
            return NoiseCaptureResult.Fail(DescribeException(ex));
        }
        finally
        {
            try
            {
                capture?.StopRecording();
            }
            catch
            {
                // 已停止/设备移除时忽略
            }

            try
            {
                capture?.Dispose();
            }
            catch
            {
                // 释放失败不影响结果
            }

            device?.Dispose();
            enumerator?.Dispose();
            stopped.Dispose();
        }
    }

    private static bool Wait(CancellationToken ct, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return !ct.IsCancellationRequested;
        }

        return !ct.WaitHandle.WaitOne(duration);
    }

    private static MMDevice GetDefaultDevice(MMDeviceEnumerator enumerator)
    {
        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }
        catch
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
        }
    }

    private static string? TryGetDefaultId(MMDeviceEnumerator enumerator)
    {
        try
        {
            using MMDevice device = GetDefaultDevice(enumerator);
            return device.ID;
        }
        catch
        {
            return null;
        }
    }

    private static string DescribeException(Exception ex)
    {
        Exception? current = ex;
        while (current is not null)
        {
            if (current is UnauthorizedAccessException)
            {
                return "系统拒绝了麦克风访问权限。请在“设置 → 隐私 → 麦克风”中允许桌面应用访问后重试。";
            }

            if (current is ArgumentException or KeyNotFoundException)
            {
                return "找不到所选麦克风，可能已被拔出。请刷新设备列表后重试。";
            }

            if (current is COMException com)
            {
                uint code = unchecked((uint)com.HResult);
                return code switch
                {
                    0x80070005 => "系统拒绝了麦克风访问权限。请在“设置 → 隐私 → 麦克风”中允许桌面应用访问后重试。",
                    0x80070490 => "找不到所选麦克风，可能已被拔出。请刷新设备列表后重试。",
                    0x88890008 => "麦克风不支持当前共享模式格式。请换一个输入设备后重试。",
                    0x88890004 => "麦克风正被其它程序独占。请关闭占用程序（如录音/会议软件）后重试。",
                    _ => $"麦克风访问失败（0x{code:X8}）。请检查设备与系统隐私设置。"
                };
            }

            current = current.InnerException;
        }

        string message = ex.Message.Trim();
        return string.IsNullOrWhiteSpace(message)
            ? "麦克风访问失败。请检查设备与系统隐私设置。"
            : $"麦克风访问失败：{message}";
    }

    /// <summary>把 WASAPI 缓冲转成单声道等效 RMS（Float32 / 16-bit PCM 均支持）。</summary>
    private sealed class SampleAccumulator
    {
        private WaveFormat? _format;
        private double _sumSquares;
        private long _sampleCount;

        public long SampleCount => _sampleCount;

        public double Rms => _sampleCount <= 0 ? 0 : Math.Sqrt(_sumSquares / _sampleCount);

        public void Configure(WaveFormat format) => _format = format;

        public void Reset()
        {
            _sumSquares = 0;
            _sampleCount = 0;
        }

        public void Add(byte[] buffer, int bytesRecorded)
        {
            if (_format is null || bytesRecorded <= 0)
            {
                return;
            }

            bool isFloat = _format.Encoding == WaveFormatEncoding.IeeeFloat ||
                           (_format.Encoding == WaveFormatEncoding.Extensible && _format.BitsPerSample == 32);
            if (isFloat)
            {
                ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, bytesRecorded & ~3));
                foreach (float sample in samples)
                {
                    double value = Math.Clamp(sample, -1f, 1f);
                    _sumSquares += value * value;
                    _sampleCount++;
                }

                return;
            }

            if (_format.BitsPerSample == 16)
            {
                ReadOnlySpan<short> samples = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, bytesRecorded & ~1));
                foreach (short sample in samples)
                {
                    double value = sample / 32768.0;
                    _sumSquares += value * value;
                    _sampleCount++;
                }

                return;
            }

            if (_format.BitsPerSample == 32)
            {
                ReadOnlySpan<int> samples = MemoryMarshal.Cast<byte, int>(buffer.AsSpan(0, bytesRecorded & ~3));
                foreach (int sample in samples)
                {
                    double value = sample / 2147483648.0;
                    _sumSquares += value * value;
                    _sampleCount++;
                }
            }
        }
    }
}

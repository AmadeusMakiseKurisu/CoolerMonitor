using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;
using CoolerMonitor.Models;

namespace CoolerMonitor.Transport;

public sealed partial class CoolerSerialClient : IAsyncDisposable
{
    private static readonly int[] BackoffSeconds = [3, 5, 10, 15, 30];

    [GeneratedRegex(@"Duty\s*Cycle\s*updated\s*to:\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex DutyCycleRegex();

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly object _ackGate = new();
    private readonly Dictionary<byte, TaskCompletionSource<bool>> _pendingAcks = new();
    private SerialPort? _port;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _reconnectCts;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _heartbeatCts;
    private Task? _readLoopTask;
    private Task? _reconnectTask;
    private Task? _heartbeatTask;

    private string? _targetPort;
    private string? _targetMac;
    private string? _targetLabel;
    private bool _autoReconnect = true;
    private bool _userDisconnected;
    private int _reconnectAttempt;
    private bool _seenState;
    private bool _heartbeatEnabled;
    private string? _lastStateSignature;

    // Phase 1：二进制帧传输（payload 仍是现有 ASCII 行，便于兼容与渐进升级）
    private const byte FrameSof1 = 0xA5;
    private const byte FrameSof2 = 0x5A;
    private const byte FrameVersion = 1;
    private const byte FrameCmd = 1;
    private const byte FrameState = 2;
    private const byte FrameRpm = 3;
    private const byte FrameAck = 4;
    private const byte FrameNak = 5;
    private const byte FrameErr = 6;
    private volatile bool _binaryMode;
    private byte _txFrameSeq;
    private readonly StringBuilder _asciiLine = new();
    // #STATE 在 v4 追加 oled/smaster/sstate/kact/kseq 后仍不足 800 字节；1024 有充足余量
    private readonly byte[] _frameBuffer = new byte[1024];
    private int _frameState;
    private int _frameLen;
    private int _framePos;
    private byte _frameType;
    private byte _frameSeq;
    private byte _frameCrcLo;
    private ushort _frameCrc;

    /// <summary>
    /// 本程序支持的最高协议版本（v4）。握手回 “#HELLO 4” 用完整功能；回 “#HELLO 3” 按旧固件降级
    /// （OLED 开关、设备请求、SCHED 临时 ssmart/时间表键都不支持），低于 v3 或高于 v4 一律拒绝。
    /// </summary>
    public const int RequiredProtocolVersion = 4;

    /// <summary>降级可用的最低协议版本；v3 帧缺少 v4 的可选字段，解析时按默认值补齐。</summary>
    public const int MinimumProtocolVersion = 3;

    // 0 表示未知（还没握手或设备没应答）；握手成功后记为 3 或 4
    private volatile int _protocolVersion;
    private volatile bool _firmwareRejected;

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public string? ActivePortName => _port?.IsOpen == true ? _port.PortName : _targetPort;
    public int? LastDutyCyclePercent { get; private set; }
    public DateTime? LastFeedbackTime { get; private set; }
    public DateTime? LastSendTime { get; private set; }
    public bool IsEnhancedProtocol { get; private set; }
    public CoolerDeviceState? LastDeviceState { get; private set; }

    /// <summary>握手得到的协议版本；0 表示未知。</summary>
    public int ProtocolVersion => _protocolVersion;

    /// <summary>握手后固件版本不在支持范围：连接保留，但除 #HELLO 外不再发任何命令。</summary>
    public bool IsFirmwareRejected => _firmwareRejected;

    /// <summary>完整 v4 固件：支持 OLED 开关、#SSTATE 时钟状态、设备按键请求与 SCHED 临时 ssmart。</summary>
    public bool SupportsFirmwareV4 => _protocolVersion >= 4;

    /// <summary>v3 旧固件降级：只能做基础/智能/时间表接管和频率，OLED 开关置灰、无设备请求。</summary>
    public bool IsDegradedV3 => _protocolVersion == 3;

    public event Action<ConnectionState, string>? StateChanged;
    public event Action<int, DateTime>? DutyCycleUpdated;
    public event Action<int, int>? RpmUpdated;
    public event Action<CoolerDeviceState>? DeviceStateUpdated;
    public event Action<bool>? EnhancedProtocolChanged;
    public event Action<LogLevel, string>? LogEmitted;

    /// <summary>
    /// 握手被拒（固件回复的版本不为 3，或重试完仍没有应答）。每次连接只触发一次；
    /// 连接保留，界面据此常驻显示“固件过旧”并提示升级固件。
    /// 与其它事件一样可能在读循环线程上触发，界面需要切回 UI 线程。
    /// </summary>
    public event Action? FirmwareRejected;

    public void SetAutoReconnect(bool enabled)
    {
        _autoReconnect = enabled;
        if (!enabled)
        {
            CancelReconnectLoop();
            if (State == ConnectionState.Reconnecting)
            {
                UpdateState(ConnectionState.Disconnected, "已停止自动重连");
            }
        }
    }

    public async Task ConnectAsync(string portName, string? bluetoothMac, string? displayLabel, bool autoReconnect)
    {
        _autoReconnect = autoReconnect;
        _userDisconnected = false;
        _targetPort = portName;
        _targetMac = bluetoothMac;
        _targetLabel = string.IsNullOrWhiteSpace(displayLabel) ? portName : displayLabel;

        CancelReconnectLoop();
        await ClosePortInternalAsync();

        _reconnectAttempt = 0;
        bool connected = await TryOpenOnceAsync(CancellationToken.None);
        if (!connected && _autoReconnect && !_userDisconnected)
        {
            StartReconnectLoop();
        }
    }

    public async Task DisconnectAsync()
    {
        _userDisconnected = true;
        CancelReconnectLoop();
        await ClosePortInternalAsync();
        ResetEnhancedState();
        LastDutyCyclePercent = null;
        UpdateState(ConnectionState.Disconnected, "已手动断开连接");
        EmitLog(LogLevel.Info, "已手动断开蓝牙串口连接");
    }

    public async Task<bool> SendTemperaturesAsync(float? cpuTemp, float? gpuTemp, bool sendZeroGpu, CancellationToken ct)
    {
        if (State != ConnectionState.Connected || _port is null)
        {
            return false;
        }

        // 温度推送不经过 SendCommandAsync，这里单独过协议门禁：握手确认 v3/v4 之前一律不发
        if (!IsProtocolAccepted)
        {
            return false;
        }

        if (!cpuTemp.HasValue && !gpuTemp.HasValue && !sendZeroGpu)
        {
            return false;
        }

        await _ioLock.WaitAsync(ct);
        try
        {
            if (_port is null || !_port.IsOpen)
            {
                HandleLinkLost("串口连接已关闭");
                return false;
            }

            if (cpuTemp.HasValue)
            {
                string cpuPayload = string.Create(CultureInfo.InvariantCulture, $"CPU{cpuTemp.Value:F1}");
                await WriteProtocolPayloadAsync(cpuPayload, ct);
            }

            float? gpuToSend = gpuTemp ?? (sendZeroGpu ? 0.0f : null);
            if (gpuToSend.HasValue)
            {
                if (cpuTemp.HasValue)
                {
                    // 给 ESP32 loop 留出短暂解析缓冲间隙，避免两条指令粘连
                    await Task.Delay(45, ct);
                }

                string gpuPayload = string.Create(CultureInfo.InvariantCulture, $"GPU{gpuToSend.Value:F1}");
                await WriteProtocolPayloadAsync(gpuPayload, ct);
            }

            LastSendTime = DateTime.Now;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            HandleLinkLost($"发送失败 ({ex.Message})");
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>在已持有 _ioLock 的情况下写出；Binary 模式自动套 Phase 1 帧。</summary>
    private async Task WriteProtocolPayloadAsync(string payload, CancellationToken ct)
    {
        if (_port is null || !_port.IsOpen)
        {
            throw new IOException("串口已关闭");
        }

        if (!_binaryMode)
        {
            _port.WriteLine(payload);
            return;
        }

        byte seq = unchecked(_txFrameSeq++);
        byte[] frame = BuildFrame(FrameCmd, Encoding.ASCII.GetBytes(payload), seq);
        await _port.BaseStream.WriteAsync(frame.AsMemory(0, frame.Length), ct);
        await _port.BaseStream.FlushAsync(ct);
    }

    private byte[] BuildFrame(byte type, byte[] payload, byte seq)
    {
        int len = payload.Length;
        var frame = new byte[7 + len + 2];
        frame[0] = FrameSof1;
        frame[1] = FrameSof2;
        frame[2] = FrameVersion;
        frame[3] = type;
        frame[4] = seq;
        frame[5] = (byte)(len & 0xFF);
        frame[6] = (byte)(len >> 8);
        Buffer.BlockCopy(payload, 0, frame, 7, len);
        ushort crc = Crc16(frame, 2, 5 + len);
        frame[7 + len] = (byte)(crc & 0xFF);
        frame[8 + len] = (byte)(crc >> 8);
        return frame;
    }

    private static bool RequiresAck(string command)
    {
        return !command.StartsWith("#PING", StringComparison.OrdinalIgnoreCase) &&
               !command.StartsWith("#GET", StringComparison.OrdinalIgnoreCase) &&
               !command.StartsWith("#HELLO", StringComparison.OrdinalIgnoreCase) &&
               !command.StartsWith("CPU", StringComparison.OrdinalIgnoreCase) &&
               !command.StartsWith("GPU", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> SendCommandFrameWithAckAsync(string command, CancellationToken ct)
    {
        byte[] payload = Encoding.ASCII.GetBytes(command);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            byte seq = unchecked(_txFrameSeq++);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_ackGate)
            {
                _pendingAcks[seq] = tcs;
            }

            try
            {
                byte[] frame = BuildFrame(FrameCmd, payload, seq);
                await _port!.BaseStream.WriteAsync(frame.AsMemory(0, frame.Length), ct);
                await _port.BaseStream.FlushAsync(ct);
                bool acked = await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(500), ct);
                return acked;
            }
            catch (TimeoutException)
            {
                // 重发下一个 seq
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                lock (_ackGate)
                {
                    _pendingAcks.Remove(seq);
                }
            }
        }

        return false;
    }

    private void CompleteAck(byte seq, bool ok)
    {
        lock (_ackGate)
        {
            if (_pendingAcks.Remove(seq, out TaskCompletionSource<bool>? tcs))
            {
                tcs.TrySetResult(ok);
            }
        }
    }

    private static ushort Crc16(byte[] data, int offset, int count)
    {
        ushort crc = 0xFFFF;
        for (int i = 0; i < count; i++)
        {
            crc ^= (ushort)(data[offset + i] << 8);
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ 0x1021)
                    : (ushort)(crc << 1);
            }
        }

        return crc;
    }

    private void ResetFrameParser()
    {
        _frameState = 0;
        _frameLen = 0;
        _framePos = 0;
        _frameType = 0;
        _frameSeq = 0;
        _frameCrc = 0;
    }

    /// <summary>
    /// 发送门禁：握手确认协议 v3/v4 之后才放行全部命令（含心跳与 #GET）；
    /// 版本不在支持范围时只放行 #HELLO，其余一律拒绝，不向设备发任何字节。
    /// </summary>
    private bool IsSendAllowed(string command)
    {
        return IsProtocolAccepted ||
               command.StartsWith("#HELLO", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsProtocolAccepted => _protocolVersion is >= MinimumProtocolVersion and <= RequiredProtocolVersion;

    /// <summary>握手已有结果：确认了协议版本，或固件被拒。</summary>
    private bool IsHandshakeSettled => _protocolVersion != 0 || _firmwareRejected;

    public async Task<bool> SendCommandAsync(string command, CancellationToken ct = default)
    {
        if (State != ConnectionState.Connected || _port is null)
        {
            return false;
        }

        if (!IsSendAllowed(command))
        {
            return false;
        }

        try
        {
            await _ioLock.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            if (_port is null || !_port.IsOpen)
            {
                HandleLinkLost("串口连接已关闭");
                return false;
            }

            if (_binaryMode && RequiresAck(command))
            {
                bool acked = await SendCommandFrameWithAckAsync(command, ct);
                LastSendTime = DateTime.Now;
                return acked;
            }

            await WriteProtocolPayloadAsync(command, ct);
            LastSendTime = DateTime.Now;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            HandleLinkLost($"发送失败 ({ex.Message})");
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public Task<bool> QueryStateAsync(CancellationToken ct = default) => SendCommandAsync("#GET", ct);

    /// <summary>
    /// v4 设备 OLED 开关（#OLED 1/0，走 ACK）。旧 v3 固件没有这条命令，直接返回 false，
    /// 界面据此把开关置灰并提示“固件不支持”。
    /// </summary>
    public Task<bool> SendOledAsync(bool enabled, CancellationToken ct = default) =>
        SupportsFirmwareV4
            ? SendCommandAsync("#OLED " + (enabled ? "1" : "0"), ct)
            : Task.FromResult(false);

    /// <summary>
    /// 电脑暂停推送温度（协议 v4 v3.3.2 的 #PAUSE 1/0，走 ACK）。
    /// 只有 v4 固件、且设备状态帧里出现过 paused= 字段（<see cref="SupportsPause"/>）才发送；
    /// 旧固件既没有这条命令也不会回显 paused，直接返回 false，界面据此不发、不改设备。
    /// </summary>
    public Task<bool> SendPauseAsync(bool paused, CancellationToken ct = default) =>
        SupportsFirmwareV4 && SupportsPause
            ? SendCommandAsync("#PAUSE " + (paused ? "1" : "0"), ct)
            : Task.FromResult(false);

    /// <summary>
    /// 设备是否支持 #PAUSE：以最近一帧 #STATE 是否带 paused= 为准（v4 v3.3.2 起）。
    /// 帧里没有这个字段（v3 / v4 旧固件）时为 false，表示旧固件不支持暂停命令。
    /// </summary>
    public bool SupportsPause => LastDeviceState?.Paused.HasValue == true;

    /// <summary>
    /// 时间表时钟状态（#SSTATE）。设备只按 sstate 画图标并原样回显；v3 固件没有这条命令，直接返回 false。
    /// 用固件文档明确支持的 key=value 写法（sstate=active smaster=1），不要用裸位置参数：
    /// 固件解析器对位置参数的支持是后加的，key=value 才是协议里写明的形式，避免旧固件整条 NAK。
    /// </summary>
    public Task<bool> SendScheduleStateAsync(DeviceScheduleState state, bool masterEnabled, CancellationToken ct = default)
    {
        if (!SupportsFirmwareV4)
        {
            return Task.FromResult(false);
        }

        return SendCommandAsync(BuildScheduleStateCommand(state, masterEnabled), ct);
    }

    /// <summary>
    /// #SSTATE 的命令行。固件按 token 的 key=value 解析（sstate=/state=、smaster=/master=），
    /// 裸位置参数只在后加的兼容分支里被接受，所以这里固定用 key=value，任何 v4 固件都能认。
    /// </summary>
    internal static string BuildScheduleStateCommand(DeviceScheduleState state, bool masterEnabled)
    {
        string text = state switch
        {
            DeviceScheduleState.Idle => "idle",
            DeviceScheduleState.Active => "active",
            DeviceScheduleState.Yielded => "yielded",
            _ => "off"
        };
        return $"#SSTATE sstate={text} smaster={(masterEnabled ? "1" : "0")}";
    }

    /// <summary>
    /// 电脑端只在“已连接、未暂停、最近一次采样有有效温度”时发送心跳，
    /// 用于避免 20 秒推送间隔时设备误判离线，同时保留 AIDA64 失效后的降速保护。
    /// </summary>
    public void SetHeartbeatEnabled(bool enabled)
    {
        _heartbeatEnabled = enabled;
        if (!enabled)
        {
            CancelHeartbeat();
            return;
        }

        if (_heartbeatTask is { IsCompleted: false })
        {
            return;
        }

        CancelHeartbeat();
        _heartbeatCts = new CancellationTokenSource();
        CancellationToken ct = _heartbeatCts.Token;
        _heartbeatTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && _heartbeatEnabled)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (!_heartbeatEnabled || State != ConnectionState.Connected)
                {
                    continue;
                }

                await SendCommandAsync("#PING", ct);
            }
        }, ct);
    }

    private async Task<bool> TryOpenOnceAsync(CancellationToken ct)
    {
        string? resolvedPort = _targetPort;

        // 若记录了蓝牙 MAC，尝试重新解析最新 COM 号，防止系统重排 COM 口
        if (!string.IsNullOrEmpty(_targetMac))
        {
            var ports = await BluetoothPortResolver.DiscoverPortsAsync(_targetMac, _targetPort);
            var matched = ports.FirstOrDefault(p =>
                !string.IsNullOrEmpty(p.BluetoothMac) &&
                p.BluetoothMac.Equals(_targetMac, StringComparison.OrdinalIgnoreCase));

            if (matched is not null)
            {
                resolvedPort = matched.PortName;
                _targetPort = resolvedPort;
            }
        }

        if (string.IsNullOrWhiteSpace(resolvedPort))
        {
            UpdateState(ConnectionState.Disconnected, "未选择有效串口");
            EmitLog(LogLevel.Warning, "未指定串口，跳过连接");
            return false;
        }

        UpdateState(
            _reconnectAttempt == 0 ? ConnectionState.Connecting : ConnectionState.Reconnecting,
            $"正在连接 {_targetLabel}...");
        EmitLog(LogLevel.Info, $"正在尝试连接 {_targetLabel} (115200 bps)...");

        await _ioLock.WaitAsync(ct);
        try
        {
            await ClosePortUnsafeAsync();

            // SerialPort.Open() 在蓝牙 SPP 上会同步阻塞等待 RFCOMM 建链，必须在后台线程执行
            SerialPort newPort = new(resolvedPort, 115200, Parity.None, 8, StopBits.One)
            {
                NewLine = "\n",
                Encoding = Encoding.ASCII,
                ReadTimeout = 1000,
                WriteTimeout = 2000,
                DtrEnable = false,
                RtsEnable = false
            };

            try
            {
                await Task.Run(() => newPort.Open(), ct);
            }
            catch
            {
                newPort.Dispose();
                throw;
            }

            _port = newPort;
            _sessionCts = new CancellationTokenSource();
            _reconnectAttempt = 0;

            UpdateState(ConnectionState.Connected, $"已连接 {_targetLabel}");
            EmitLog(LogLevel.Success, $"成功连接 {_targetLabel}");

            _binaryMode = false;
            ResetHandshake();
            _asciiLine.Clear();
            ResetFrameParser();
            _txFrameSeq = 0;
            _readLoopTask = Task.Run(() => ReadLoop(newPort, _sessionCts.Token));

            // Phase 1 握手：设备回 "#HELLO 3" 后才切换到二进制帧；版本不为 3 时连接保留，
            // 但除 #HELLO 外不再发任何命令。重试几次，覆盖蓝牙建链后首包丢失/
            // 固件刚好在处理连接状态的窗口。
            CancellationToken sessionToken = _sessionCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(60, sessionToken);
                    for (int attempt = 0; attempt < 3 && !IsHandshakeSettled; attempt++)
                    {
                        await SendCommandAsync("#HELLO", sessionToken);
                        await Task.Delay(700, sessionToken);
                    }

                    // 设备可能已经切到二进制，但 "#HELLO 3" 的 ASCII 回复丢了；
                    // 此时 ASCII 重试会被设备当作二进制帧忽略。补发一个二进制
                    // CMD #HELLO，设备会再次回 ASCII #HELLO 3，从而恢复握手。
                    for (int attempt = 0; attempt < 2 && !IsHandshakeSettled; attempt++)
                    {
                        await SendBinaryHelloProbeAsync(sessionToken);
                        await Task.Delay(500, sessionToken);
                    }

                    // 重试完仍没有应答：只可能是蓝牙首包丢失/设备反应慢，不能当成固件过旧——
                    // 迟到的 "#HELLO 3" 仍要能正常接收。连接保留、继续只放行 #HELLO，
                    // 并在后台每隔几秒再握手一轮（交替 ASCII 与二进制探测，覆盖设备已经切到帧模式的情况）。
                    for (int round = 0; round < 12 && !IsHandshakeSettled; round++)
                    {
                        await Task.Delay(5000, sessionToken);
                        if (IsHandshakeSettled || sessionToken.IsCancellationRequested || State != ConnectionState.Connected)
                        {
                            break;
                        }

                        await SendCommandAsync("#HELLO", sessionToken);
                        await Task.Delay(700, sessionToken);
                        if (!IsHandshakeSettled)
                        {
                            await SendBinaryHelloProbeAsync(sessionToken);
                        }
                    }

                    if (!IsHandshakeSettled &&
                        !sessionToken.IsCancellationRequested &&
                        State == ConnectionState.Connected)
                    {
                        EmitLog(LogLevel.Warning, "握手超时：设备仍未应答 #HELLO，连接保留；迟到的应答仍会接收，也可以断开后重连");
                    }
                }
                catch
                {
                    // ignore
                }
            });

            StartEnhancedProbe();

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            string friendlyReason = SimplifyBluetoothError(ex);
            EmitLog(LogLevel.Warning, $"连接 {resolvedPort} 未成功: {friendlyReason}");
            if (!_autoReconnect || _userDisconnected)
            {
                UpdateState(ConnectionState.Disconnected, $"连接失败: {friendlyReason}");
            }
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private void ReadLoop(SerialPort port, CancellationToken ct)
    {
        var buffer = new byte[1024];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                int read = port.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    continue;
                }

                // 固件被拒后丢弃入站字节：旧固件可能已在发二进制帧，不再当文本解析、也不记进日志
                if (_firmwareRejected)
                {
                    continue;
                }

                LastFeedbackTime = DateTime.Now;
                for (int i = 0; i < read; i++)
                {
                    if (_binaryMode)
                    {
                        FeedBinary(buffer[i]);
                    }
                    else
                    {
                        FeedLine(buffer[i]);
                    }
                }
            }
            catch (TimeoutException)
            {
                // 正常读取超时，继续轮询并检查串口是否仍在系统中
                if (!port.IsOpen)
                {
                    HandleLinkLost("蓝牙串口连接已断开");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                if (!ct.IsCancellationRequested)
                {
                    HandleLinkLost($"读取中断 ({SimplifyBluetoothError(ex)})");
                }
                return;
            }
        }
    }

    private async Task SendBinaryHelloProbeAsync(CancellationToken ct)
    {
        if (_port is not { IsOpen: true } port)
        {
            return;
        }

        try
        {
            await _ioLock.WaitAsync(ct);
            try
            {
                byte seq = unchecked(_txFrameSeq++);
                byte[] frame = BuildFrame(FrameCmd, Encoding.ASCII.GetBytes("#HELLO"), seq);
                await port.BaseStream.WriteAsync(frame.AsMemory(0, frame.Length), ct);
                await port.BaseStream.FlushAsync(ct);
            }
            finally
            {
                _ioLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // 连接已取消
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 握手探测失败时保持 ASCII 模式，由后续重连处理
        }
    }

    private void FeedLine(byte b)
    {
        if (b == (byte)'\n')
        {
            string line = _asciiLine.ToString().Trim();
            _asciiLine.Clear();
            if (line.Length > 0)
            {
                HandleAsciiLine(line);
            }
        }
        else if (b != (byte)'\r')
        {
            if (_asciiLine.Length < 1024)
            {
                _asciiLine.Append((char)b);
            }
            else
            {
                _asciiLine.Clear();
            }
        }
    }

    private void HandleAsciiLine(string line)
    {
        if (line.StartsWith("#HELLO", StringComparison.Ordinal))
        {
            HandleHelloReply(line);
            return;
        }

        if (line.StartsWith("#RPM ", StringComparison.Ordinal))
        {
            string[] parts = line[5..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int liveDuty) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int liveRpm))
            {
                liveDuty = Math.Clamp(liveDuty, 0, 100);
                liveRpm = Math.Max(0, liveRpm);
                LastDutyCyclePercent = liveDuty;
                RpmUpdated?.Invoke(liveDuty, liveRpm);
            }

            return;
        }

        if (line.StartsWith("#STATE ", StringComparison.Ordinal))
        {
            HandleStateLine(line);
            return;
        }

        if (line.StartsWith("#ERR", StringComparison.Ordinal))
        {
            string reason = line.Length > 4 ? line[4..].Trim() : string.Empty;
            EmitLog(LogLevel.Warning, $"设备拒绝指令: {reason}");
            return;
        }

        Match match = DutyCycleRegex().Match(line);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int duty))
        {
            duty = Math.Clamp(duty, 0, 100);
            LastDutyCyclePercent = duty;
            DutyCycleUpdated?.Invoke(duty, LastFeedbackTime ?? DateTime.Now);
            EmitLog(LogLevel.Info, $"散热器反馈: 当前风速占空比 {duty}%");
        }
        else
        {
            EmitLog(LogLevel.Info, $"设备回传: {line}");
        }
    }

    /// <summary>
    /// 握手应答接受 “#HELLO 4”（完整功能）和 “#HELLO 3”（旧固件降级）：
    /// 两者都进入二进制帧模式并补发 #GET；其它版本（含无法解析的应答）连接保留、
    /// 除 #HELLO 外不再发命令、入站字节丢弃，由界面提示“固件版本过旧”。
    /// 完全没有应答不走这里，见连接后的重试循环。
    /// </summary>
    private void HandleHelloReply(string line)
    {
        string versionText = line["#HELLO".Length..].Trim();
        int version = 0;
        bool accepted = versionText.Length is > 0 and <= 3 &&
                        int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out version) &&
                        version is >= MinimumProtocolVersion and <= RequiredProtocolVersion;
        if (!accepted)
        {
            string shown = line.Length > 24 ? line[..24] + "…" : line;
            RejectFirmware($"设备回复 {shown}");
            return;
        }

        // 先开二进制再记版本：发送门禁看到版本时才放行，读循环必然已经按帧解析
        _binaryMode = true;
        _protocolVersion = version;
        EmitLog(
            LogLevel.Info,
            version >= 4
                ? "设备支持 Phase 1 二进制帧（协议 v4：OLED 开关 / 设备请求 / 时间表状态）"
                : "设备支持 Phase 1 二进制帧（协议 v3 旧固件降级：OLED 开关与设备请求不可用）");

        // #GET 挪到握手成功之后；读循环不能等 IO 锁，放到线程池去发
        _ = Task.Run(async () =>
        {
            try
            {
                await QueryStateAsync();
            }
            catch
            {
                // 连接刚好关闭时忽略
            }
        });
    }

    /// <summary>固件被拒（明确收到非 3 的版本号）：每次连接只提示一次，连接保留；没应答不算被拒。</summary>
    private void RejectFirmware(string detail)
    {
        if (_firmwareRejected)
        {
            return;
        }

        _firmwareRejected = true;
        EmitLog(
            LogLevel.Warning,
            $"固件版本不受支持，请升级固件（{detail}，本程序接受协议 v{MinimumProtocolVersion}–v{RequiredProtocolVersion}）；已停止下发指令，连接保留");
        FirmwareRejected?.Invoke();
    }

    /// <summary>握手状态归零（版本未知、未被拒）；重新打开串口和断开时都从这里走。</summary>
    private void ResetHandshake()
    {
        _protocolVersion = 0;
        _firmwareRejected = false;
    }

    private void FeedBinary(byte b)
    {
        switch (_frameState)
        {
            case 0:
                if (b == FrameSof1) _frameState = 1;
                break;
            case 1:
                _frameState = b == FrameSof2 ? 2 : (b == FrameSof1 ? 1 : 0);
                break;
            case 2:
                if (b != FrameVersion)
                {
                    ResetFrameParser();
                    break;
                }

                _frameState = 3;
                break;
            case 3:
                _frameType = b;
                _frameState = 4;
                break;
            case 4:
                _frameSeq = b;
                _frameState = 5;
                break;
            case 5:
                _frameLen = b;
                _frameState = 6;
                break;
            case 6:
                _frameLen |= b << 8;
                _framePos = 0;
                if (_frameLen > _frameBuffer.Length - 1)
                {
                    EmitLog(LogLevel.Warning, "二进制帧长度超限，已丢弃");
                    ResetFrameParser();
                }
                else
                {
                    _frameState = _frameLen == 0 ? 8 : 7;
                }

                break;
            case 7:
                _frameBuffer[_framePos++] = b;
                if (_framePos >= _frameLen)
                {
                    _frameState = 8;
                }

                break;
            case 8:
                _frameCrcLo = b;
                _frameState = 9;
                break;
            case 9:
                _frameCrc = (ushort)(_frameCrcLo | (b << 8));
                if (_frameCrc != Crc16Payload())
                {
                    EmitLog(LogLevel.Warning, "二进制帧 CRC 校验失败，已丢弃");
                    ResetFrameParser();
                    break;
                }

                HandleFramePayload();
                ResetFrameParser();
                break;
            default:
                ResetFrameParser();
                break;
        }
    }

    private ushort Crc16Payload()
    {
        ushort crc = Crc16Update(0xFFFF, FrameVersion);
        crc = Crc16Update(crc, _frameType);
        crc = Crc16Update(crc, _frameSeq);
        crc = Crc16Update(crc, (byte)(_frameLen & 0xFF));
        crc = Crc16Update(crc, (byte)(_frameLen >> 8));
        for (int i = 0; i < _frameLen; i++)
        {
            crc = Crc16Update(crc, _frameBuffer[i]);
        }

        return crc;
    }

    private static ushort Crc16Update(ushort crc, byte data)
    {
        crc ^= (ushort)(data << 8);
        for (int bit = 0; bit < 8; bit++)
        {
            crc = (crc & 0x8000) != 0
                ? (ushort)((crc << 1) ^ 0x1021)
                : (ushort)(crc << 1);
        }

        return crc;
    }

    private void HandleFramePayload()
    {
        if (_frameType == FrameAck)
        {
            if (_frameLen >= 1)
            {
                CompleteAck(_frameBuffer[0], true);
            }

            return;
        }

        if (_frameType == FrameNak)
        {
            byte seq = _frameLen > 0 ? _frameBuffer[0] : (byte)0;
            string reason = _frameLen > 1
                ? Encoding.ASCII.GetString(_frameBuffer, 1, _frameLen - 1)
                : string.Empty;
            CompleteAck(seq, false);
            EmitLog(LogLevel.Warning, $"设备 NAK seq={seq}: {reason}");
            return;
        }

        string text = Encoding.ASCII.GetString(_frameBuffer, 0, _frameLen)
            .TrimEnd('\r', '\n');
        if (_frameType == FrameState || _frameType == FrameRpm)
        {
            HandleAsciiLine(text);
        }
        else if (_frameType == FrameErr)
        {
            HandleAsciiLine("#ERR " + text);
        }
    }

    private void HandleStateLine(string line)
    {
        // 握手确认 v3 之前的状态帧不采纳：固件一连上就会先发一帧 ASCII #STATE，
        // 版本还没确认时不能据此把界面切到“已就绪”，握手成功后 #GET 马上会补一帧
        if (!IsProtocolAccepted)
        {
            return;
        }

        if (!TryParseState(line, out CoolerDeviceState? state) || state is null)
        {
            EmitLog(LogLevel.Warning, $"无法解析设备状态: {line}");
            return;
        }

        bool firstState = !_seenState;
        _seenState = true;
        try
        {
            _probeCts?.Cancel();
        }
        catch
        {
            // ignore
        }

        if (!IsEnhancedProtocol || firstState)
        {
            IsEnhancedProtocol = true;
            EnhancedProtocolChanged?.Invoke(true);
        }

        LastDeviceState = state;
        LastDutyCyclePercent = state.Duty;

        string signature = BuildStateSignature(state);
        if (!string.Equals(signature, _lastStateSignature, StringComparison.Ordinal))
        {
            _lastStateSignature = signature;
            EmitLog(LogLevel.Info, $"设备状态: {DescribeState(state)}");
        }

        DeviceStateUpdated?.Invoke(state);
    }

    private static string BuildStateSignature(CoolerDeviceState state)
    {
        var sb = new StringBuilder();
        sb.Append(state.IsManual ? "M" : state.SlotNumber.ToString(CultureInfo.InvariantCulture));
        sb.Append("|man").Append(state.ManualDuty);
        sb.Append("|gear").Append(state.GearNumber);
        sb.Append("|smart").Append(state.SmartOn ? 1 : 0);
        sb.Append("|sched").Append(state.SchedOn ? 1 : 0);
        sb.Append("|ssmart").Append(state.SchedSmart ? 1 : 0);
        sb.Append("|cal").Append(state.Calibration);
        sb.Append("|src").Append(state.LastSource);
        // v4 显示状态；设备请求（kseq）不放进签名，避免 2 秒窗口内每帧都刷一条状态日志
        sb.Append("|oled").Append(state.DisplayOn ? 1 : 0);
        sb.Append("|paused").Append(state.Paused switch { true => 1, false => 0, _ => -1 });
        sb.Append("|smaster").Append(state.ScheduleMasterOn switch { true => 1, false => 0, _ => -1 });
        sb.Append("|sstate").Append(state.ScheduleState switch
        {
            DeviceScheduleState.Off => "off",
            DeviceScheduleState.Idle => "idle",
            DeviceScheduleState.Active => "active",
            DeviceScheduleState.Yielded => "yielded",
            _ => "?"
        });
        sb.Append('|');
        sb.Append(state.SlotCount);
        foreach (CoolerSlotState slot in state.Slots)
        {
            sb.Append('|');
            sb.Append(slot.Name);
            sb.Append(';');
            sb.Append(FanCurve.ToProtocol(slot.Points));
        }

        return sb.ToString();
    }

    /// <summary>状态变化日志用：写明基础（SLOT / GEAR / MANUAL）、附加（智能、时间表、校准、暂停）、输出和来源。</summary>
    private static string DescribeState(CoolerDeviceState state)
    {
        string basis;
        if (state.IsManual)
        {
            basis = state.GearNumber > 0
                ? $"GEAR {state.GearNumber}（{state.ManualDuty}%）"
                : $"MANUAL {state.ManualDuty}%";
        }
        else
        {
            string slotName = state.SlotNumber >= 1 && state.SlotNumber <= state.Slots.Count
                ? $" {state.Slots[state.SlotNumber - 1].Name}"
                : string.Empty;
            basis = $"SLOT {state.SlotNumber}/{state.SlotCount}{slotName}";
        }

        var addOns = new List<string>(4);
        if (state.SmartOn)
        {
            addOns.Add("智能调节");
        }

        if (state.SchedOn)
        {
            addOns.Add(state.SchedSmart ? "时间表接管（该时段开智能）" : "时间表接管");
        }

        if (state.Calibration == 1)
        {
            addOns.Add("校准 CALIB");
        }
        else if (state.Calibration == 2)
        {
            addOns.Add("测底噪 AMBIENT");
        }

        if (state.ScheduleState != DeviceScheduleState.Unknown)
        {
            addOns.Add(state.ScheduleState switch
            {
                DeviceScheduleState.Off => "时间表关",
                DeviceScheduleState.Idle => "时间表空闲",
                DeviceScheduleState.Active => "时间表接管",
                DeviceScheduleState.Yielded => "时间表已让出",
                _ => "时间表状态未知"
            });
        }

        if (!state.DisplayOn)
        {
            addOns.Add("屏幕关闭");
        }

        if (state.Paused == true)
        {
            addOns.Add("电脑暂停推送");
        }

        string addOnText = addOns.Count > 0 ? string.Join(" + ", addOns) : "无";
        string source = state.LastSource == 'k' ? "设备按键" : "电脑";
        return $"基础 {basis} · 附加 {addOnText} · 输出 {state.Duty}% · 来源 {source}";
    }

    private static bool TryParseState(string line, out CoolerDeviceState? state)
    {
        state = null;
        const string prefix = "#STATE ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string body = line[prefix.Length..].Trim();
        foreach (string token in body.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = token.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            map[token[..eq]] = token[(eq + 1)..];
        }

        if (!map.TryGetValue("duty", out string? dutyText) ||
            !int.TryParse(dutyText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int duty) ||
            duty is < 0 or > 100)
        {
            return false;
        }

        // 协议 v3 的必填字段：缺失或越界都按解析失败处理，整帧丢弃（v4 可选字段在下面单独宽松解析）
        if (!map.TryGetValue("man", out string? manText) ||
            !int.TryParse(manText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int manualDuty) ||
            manualDuty is < 0 or > 100)
        {
            return false;
        }

        if (!map.TryGetValue("gear", out string? gearText) ||
            !int.TryParse(gearText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gearNumber) ||
            gearNumber < 0 ||
            gearNumber > NameRules.MaxGears)
        {
            return false;
        }

        if (!TryParseFlag(map, "smart", out bool smartOn) ||
            !TryParseFlag(map, "sched", out bool schedOn) ||
            !TryParseFlag(map, "ssmart", out bool schedSmart))
        {
            return false;
        }

        if (!map.TryGetValue("cal", out string? calText) ||
            !int.TryParse(calText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int calibration) ||
            calibration < 0 ||
            calibration > 2)
        {
            return false;
        }

        if (!map.TryGetValue("src", out string? srcText) ||
            (srcText != "p" && srcText != "k"))
        {
            return false;
        }

        if (!map.TryGetValue("freq", out string? freqText) ||
            !int.TryParse(freqText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int freq) ||
            freq is < 400 or > 40000)
        {
            return false;
        }

        if (!map.TryGetValue("period", out string? periodText) ||
            !int.TryParse(periodText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int period) ||
            period is < 1 or > 60)
        {
            return false;
        }

        if (!map.TryGetValue("offduty", out string? offDutyText) ||
            !int.TryParse(offDutyText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int offDuty) ||
            offDuty is < 0 or > 100)
        {
            return false;
        }

        if (!map.TryGetValue("slots", out string? slotsText) ||
            !TryParseSlots(slotsText, out List<CoolerSlotState>? slots, out int slotCount))
        {
            return false;
        }

        if (!map.TryGetValue("mode", out string? modeText))
        {
            return false;
        }

        bool isManual = modeText.Equals("M", StringComparison.OrdinalIgnoreCase);
        int slotNumber = 0;
        if (!isManual)
        {
            if (!int.TryParse(modeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out slotNumber) ||
                slotNumber < 1 ||
                slotNumber > slotCount)
            {
                return false;
            }
        }

        bool pcConnected = map.TryGetValue("pc", out string? pcText) && pcText == "1";

        // 协议 v4 的可选字段：v3 旧固件没有这些键，缺字段不能导致整帧失败；
        // 字段存在但格式不对也按缺省处理（v3 降级时屏幕本来就是点亮的）。
        bool displayOn = TryParseOptionalFlag(map, "oled", fallback: true);
        bool? scheduleMaster = null;
        if (map.TryGetValue("smaster", out string? masterText) &&
            int.TryParse(masterText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int masterFlag) &&
            masterFlag is 0 or 1)
        {
            scheduleMaster = masterFlag == 1;
        }

        DeviceScheduleState scheduleState = TryParseOptionalScheduleState(map);
        // v3.3.2：paused=1/0 表示电脑已暂停推送。缺失（v3/旧 v4 固件）保持 null = 不支持暂停命令，
        // 不能当成 false，否则老固件会被误判为“已确认未暂停”而收到它不认识的 #PAUSE。
        bool? paused = null;
        if (map.TryGetValue("paused", out string? pausedText) &&
            int.TryParse(pausedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pausedFlag) &&
            pausedFlag is 0 or 1)
        {
            paused = pausedFlag == 1;
        }

        DeviceRequest? request = TryParseRequest(map);

        state = new CoolerDeviceState
        {
            IsManual = isManual,
            SlotNumber = isManual ? 0 : slotNumber,
            SlotCount = slotCount,
            Slots = slots!,
            Duty = duty,
            ManualDuty = manualDuty,
            GearNumber = gearNumber,
            SmartOn = smartOn,
            SchedOn = schedOn,
            SchedSmart = schedSmart,
            Calibration = calibration,
            LastSource = srcText![0],
            FrequencyHz = freq,
            PeriodSeconds = period,
            OffDuty = offDuty,
            PcConnected = pcConnected,
            DisplayOn = displayOn,
            ScheduleMasterOn = scheduleMaster,
            ScheduleState = scheduleState,
            Paused = paused,
            Request = request,
            UpdatedAt = DateTime.Now
        };
        return true;
    }

    /// <summary>可选 0/1 开关：字段不存在或格式不对都返回 fallback，不丢整帧。</summary>
    private static bool TryParseOptionalFlag(Dictionary<string, string> map, string key, bool fallback)
    {
        if (!map.TryGetValue(key, out string? text))
        {
            return fallback;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int flag)
            ? flag switch { 0 => false, 1 => true, _ => fallback }
            : fallback;
    }

    /// <summary>sstate=off|idle|active|yielded；缺失或未知都返回 Unknown。</summary>
    private static DeviceScheduleState TryParseOptionalScheduleState(Dictionary<string, string> map)
    {
        if (!map.TryGetValue("sstate", out string? text))
        {
            return DeviceScheduleState.Unknown;
        }

        return text.ToLowerInvariant() switch
        {
            "off" => DeviceScheduleState.Off,
            "idle" => DeviceScheduleState.Idle,
            "active" => DeviceScheduleState.Active,
            "yielded" => DeviceScheduleState.Yielded,
            _ => DeviceScheduleState.Unknown
        };
    }

    /// <summary>
    /// 设备请求：优先 kact+kseq，兼容等价的 req=action:seq；序号从 1 开始。
    /// 字段不完整/动作非法时返回 null，不影响其它状态。
    /// </summary>
    private static DeviceRequest? TryParseRequest(Dictionary<string, string> map)
    {
        if (map.TryGetValue("kact", out string? action) &&
            map.TryGetValue("kseq", out string? seqText) &&
            int.TryParse(seqText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int kseq) &&
            IsValidRequestAction(action) &&
            kseq > 0)
        {
            return new DeviceRequest(action, kseq);
        }

        if (map.TryGetValue("req", out string? reqText))
        {
            int colon = reqText.IndexOf(':');
            if (colon > 0 &&
                IsValidRequestAction(reqText[..colon]) &&
                int.TryParse(reqText[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int reqSeq) &&
                reqSeq > 0)
            {
                return new DeviceRequest(reqText[..colon], reqSeq);
            }
        }

        return null;
    }

    private static bool IsValidRequestAction(string? action) =>
        !string.IsNullOrWhiteSpace(action) &&
        action.Length <= 24 &&
        action.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    /// <summary>只接受 0 或 1 的开关位。</summary>
    private static bool TryParseFlag(Dictionary<string, string> map, string key, out bool value)
    {
        value = false;
        if (!map.TryGetValue(key, out string? text) ||
            !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int flag) ||
            flag is not (0 or 1))
        {
            return false;
        }

        value = flag == 1;
        return true;
    }

    private static bool TryParseSlots(string text, out List<CoolerSlotState>? slots, out int count)
    {
        slots = null;
        count = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string[] parts = text.Split('|');
        if (parts.Length == 0 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out count) ||
            count < 0 ||
            count > NameRules.MaxSlots)
        {
            return false;
        }

        if (parts.Length - 1 != count)
        {
            return false;
        }

        var parsed = new List<CoolerSlotState>(count);
        for (int i = 1; i < parts.Length; i++)
        {
            string segment = parts[i];
            int semi = segment.IndexOf(';');
            if (semi <= 0 || semi >= segment.Length - 1)
            {
                return false;
            }

            string name = segment[..semi];
            if (!NameRules.IsValidSlotName(name, out _))
            {
                return false;
            }

            if (!FanCurve.TryParse(segment[(semi + 1)..], out List<FanCurvePoint> points, out _))
            {
                return false;
            }

            parsed.Add(new CoolerSlotState { Name = name, Points = points });
        }

        slots = parsed;
        return true;
    }

    private void HandleLinkLost(string reason)
    {
        if (_userDisconnected || State == ConnectionState.Reconnecting || State == ConnectionState.Disconnected)
        {
            return;
        }

        EmitLog(LogLevel.Warning, $"蓝牙链路中断: {reason}");
        _ = Task.Run(async () =>
        {
            await ClosePortInternalAsync();
            ResetEnhancedState();
            if (_autoReconnect && !_userDisconnected)
            {
                StartReconnectLoop();
            }
            else
            {
                UpdateState(ConnectionState.Disconnected, $"连接已断开: {reason}");
            }
        });
    }

    private void StartReconnectLoop()
    {
        CancelReconnectLoop();
        _reconnectCts = new CancellationTokenSource();
        CancellationToken ct = _reconnectCts.Token;

        _reconnectTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && _autoReconnect && !_userDisconnected)
            {
                int delaySec = BackoffSeconds[Math.Min(_reconnectAttempt, BackoffSeconds.Length - 1)];
                _reconnectAttempt++;

                UpdateState(ConnectionState.Reconnecting, $"设备离线，{delaySec} 秒后重试 (第 {_reconnectAttempt} 次)");
                EmitLog(LogLevel.Info, $"散热器暂不可达，{delaySec} 秒后静默重试（第 {_reconnectAttempt} 次）");

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySec), ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                bool ok = await TryOpenOnceAsync(ct);
                if (ok)
                {
                    return;
                }
            }
        }, ct);
    }

    private void StartEnhancedProbe()
    {
        _seenState = false;
        CancelEnhancedProbe();
        _probeCts = new CancellationTokenSource();
        CancellationToken ct = _probeCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!ct.IsCancellationRequested && !_seenState && State == ConnectionState.Connected)
            {
                IsEnhancedProtocol = false;
                EnhancedProtocolChanged?.Invoke(false);
            }
        }, ct);
    }

    private void CancelEnhancedProbe()
    {
        try
        {
            _probeCts?.Cancel();
            _probeCts?.Dispose();
        }
        catch
        {
            // ignore
        }
        finally
        {
            _probeCts = null;
        }
    }

    private void CancelHeartbeat()
    {
        try
        {
            _heartbeatCts?.Cancel();
            _heartbeatCts?.Dispose();
        }
        catch
        {
            // ignore
        }
        finally
        {
            _heartbeatCts = null;
        }
    }

    private void ResetEnhancedState()
    {
        bool wasEnhanced = IsEnhancedProtocol;
        IsEnhancedProtocol = false;
        LastDeviceState = null;
        _seenState = false;
        _lastStateSignature = null;
        ResetHandshake();
        CancelEnhancedProbe();
        CancelHeartbeat();
        if (wasEnhanced)
        {
            EnhancedProtocolChanged?.Invoke(false);
        }
    }

    private void CancelReconnectLoop()
    {
        try
        {
            _reconnectCts?.Cancel();
            _reconnectCts?.Dispose();
        }
        catch
        {
            // ignore
        }
        finally
        {
            _reconnectCts = null;
        }
    }

    private async Task ClosePortInternalAsync()
    {
        await _ioLock.WaitAsync();
        try
        {
            await ClosePortUnsafeAsync();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task ClosePortUnsafeAsync()
    {
        CancelHeartbeat();
        CancelEnhancedProbe();

        try
        {
            _sessionCts?.Cancel();
        }
        catch
        {
            // ignore
        }

        SerialPort? portToClose = _port;
        _port = null;

        if (portToClose is not null)
        {
            try
            {
                if (portToClose.IsOpen)
                {
                    portToClose.DiscardInBuffer();
                    portToClose.DiscardOutBuffer();
                    portToClose.Close();
                }
            }
            catch
            {
                // ignore
            }
            finally
            {
                portToClose.Dispose();
            }
        }

        if (_readLoopTask is not null)
        {
            try
            {
                await _readLoopTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // ignore
            }
            _readLoopTask = null;
        }

        _sessionCts?.Dispose();
        _sessionCts = null;
    }

    private static string SimplifyBluetoothError(Exception ex)
    {
        string msg = ex.Message.Trim();
        if (msg.Contains("信号灯超时", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("semaphore timeout", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            return "蓝牙连接超时（散热器可能未通电或超出蓝牙范围）";
        }

        if (msg.Contains("访问被拒绝", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Access", StringComparison.OrdinalIgnoreCase))
        {
            return "串口被其他程序占用（请检查旧版程序是否仍在后台运行）";
        }

        if (msg.Contains("不存在", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("not exist", StringComparison.OrdinalIgnoreCase))
        {
            return "串口不存在（请点击刷新端口列表）";
        }

        return msg;
    }

    private void UpdateState(ConnectionState state, string detail)
    {
        State = state;
        StateChanged?.Invoke(state, detail);
    }

    private void EmitLog(LogLevel level, string message)
    {
        LogEmitted?.Invoke(level, message);
    }

    public async ValueTask DisposeAsync()
    {
        _userDisconnected = true;
        CancelReconnectLoop();
        ResetEnhancedState();
        if (_reconnectTask is not null)
        {
            try { await _reconnectTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }

        if (_heartbeatTask is not null)
        {
            try { await _heartbeatTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }

        await ClosePortInternalAsync();
        _ioLock.Dispose();
    }
}

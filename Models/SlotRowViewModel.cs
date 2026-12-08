using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace CoolerMonitor.Models;

public sealed class SlotRowViewModel : INotifyPropertyChanged
{
    private int _position;
    private CurveProfile? _profile;
    private string _slotName = string.Empty;
    private bool _isNameValid = true;
    private string? _nameError;
    private bool _deleteArmed;
    private bool _isActiveBase;
    private bool _isScheduleTarget;

    public int Position
    {
        get => _position;
        set
        {
            if (_position == value)
            {
                return;
            }

            _position = value;
            OnPropertyChanged();
        }
    }

    public CurveProfile? Profile
    {
        get => _profile;
        set
        {
            if (ReferenceEquals(_profile, value))
            {
                return;
            }

            _profile = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurveSummary));
            OnPropertyChanged(nameof(CurveDutyText));
            OnPropertyChanged(nameof(CurveRpmText));
        }
    }

    public string SlotName
    {
        get => _slotName;
        set
        {
            if (_slotName == value)
            {
                return;
            }

            _slotName = value;
            OnPropertyChanged();
        }
    }

    public bool IsNameValid
    {
        get => _isNameValid;
        private set
        {
            if (_isNameValid == value)
            {
                return;
            }

            _isNameValid = value;
            OnPropertyChanged();
        }
    }

    public string? NameError
    {
        get => _nameError;
        private set
        {
            if (_nameError == value)
            {
                return;
            }

            _nameError = value;
            OnPropertyChanged();
        }
    }

    public string CurveSummary => Profile?.Summary ?? string.Empty;

    /// <summary>槽位曲线上最高点的占空比，仅作列表预览；没有曲线时显示 —。</summary>
    public string CurveDutyText
    {
        get
        {
            if (Profile?.Points is not { Count: > 0 } points)
            {
                return "—";
            }

            int duty = points.Max(p => p.DutyPercent);
            return duty.ToString(CultureInfo.InvariantCulture) + "%";
        }
    }

    /// <summary>槽位曲线上最高点的 RPM（按占空比换算），仅作列表预览。</summary>
    public string CurveRpmText
    {
        get
        {
            if (Profile?.Points is not { Count: > 0 } points)
            {
                return "—";
            }

            int rpm = points.Max(p => p.Rpm);
            return rpm.ToString("N0", CultureInfo.InvariantCulture) + " RPM";
        }
    }

    /// <summary>
    /// 行删除按钮的两步确认状态（只用于界面，不持久化）：第一次点为 true（显示红色 ×），
    /// 第二次才真正删除；无超时，点页面其它位置复位。与时间表行共用同一套交互。
    /// </summary>
    public bool DeleteArmed
    {
        get => _deleteArmed;
        set
        {
            if (_deleteArmed == value)
            {
                return;
            }

            _deleteArmed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DeleteLabel));
        }
    }

    public string DeleteLabel => _deleteArmed ? "×" : "−";

    /// <summary>
    /// 行首绿色活动条（只用于界面，不持久化）：当前设备基础就是这个槽位。
    /// 由 MainWindow.UpdateRowActivityIndicators 按设备状态写入。
    /// </summary>
    public bool IsActiveBase
    {
        get => _isActiveBase;
        set
        {
            if (_isActiveBase == value)
            {
                return;
            }

            _isActiveBase = value;
            OnPropertyChanged();
        }
    }

    /// <summary>当前时间表接管目标是否指向这个槽位（只用于界面，不持久化）。</summary>
    public bool IsScheduleTarget
    {
        get => _isScheduleTarget;
        set
        {
            if (_isScheduleTarget == value)
            {
                return;
            }

            _isScheduleTarget = value;
            OnPropertyChanged();
        }
    }

    public void SetNameValidation(bool valid, string? error)
    {
        IsNameValid = valid;
        NameError = error;
    }

    public void RefreshCurveSummary()
    {
        OnPropertyChanged(nameof(CurveSummary));
        OnPropertyChanged(nameof(CurveDutyText));
        OnPropertyChanged(nameof(CurveRpmText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

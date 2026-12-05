using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CoolerMonitor.Models;

public sealed class SlotRowViewModel : INotifyPropertyChanged
{
    private int _position;
    private CurveProfile? _profile;
    private string _slotName = string.Empty;
    private bool _isNameValid = true;
    private string? _nameError;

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

    public void SetNameValidation(bool valid, string? error)
    {
        IsNameValid = valid;
        NameError = error;
    }

    public void RefreshCurveSummary()
    {
        OnPropertyChanged(nameof(CurveSummary));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

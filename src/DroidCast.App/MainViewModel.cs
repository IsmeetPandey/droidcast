using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DroidCast.App;

/// <summary>
/// View model managing shell chrome visibility, device power toggle state, status/diagnostics text, and package list.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged
{
    private bool _isDrawerOpen;
    private bool _isMicroBarVisible = true;
    private bool _isFullscreen;
    private bool _isPhoneScreenOff;
    private bool _isDiagnosticsVisible;
    private bool _isGameFilterEnabled = true;
    private string _statusText = "Waiting for USB or wireless ADB device...";
    private string _diagnosticsText = "FPS 0.0 | Read 0.0 ms | Dec 0.0 ms | Pres 0.0 ms | Drops 0 | Bottleneck None";
    private string? _activeSerial;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsDrawerOpen
    {
        get => _isDrawerOpen;
        set => SetProperty(ref _isDrawerOpen, value);
    }

    public bool IsMicroBarVisible
    {
        get => _isMicroBarVisible;
        set
        {
            if (SetProperty(ref _isMicroBarVisible, value))
            {
                OnPropertyChanged(nameof(IsEffectiveMicroBarVisible));
            }
        }
    }

    public bool IsFullscreen
    {
        get => _isFullscreen;
        set
        {
            if (SetProperty(ref _isFullscreen, value))
            {
                OnPropertyChanged(nameof(IsEffectiveMicroBarVisible));
            }
        }
    }

    public bool IsEffectiveMicroBarVisible => IsMicroBarVisible && !IsFullscreen;

    public bool IsPhoneScreenOff
    {
        get => _isPhoneScreenOff;
        set => SetProperty(ref _isPhoneScreenOff, value);
    }

    public bool IsDiagnosticsVisible
    {
        get => _isDiagnosticsVisible;
        set => SetProperty(ref _isDiagnosticsVisible, value);
    }

    public bool IsGameFilterEnabled
    {
        get => _isGameFilterEnabled;
        set => SetProperty(ref _isGameFilterEnabled, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public string DiagnosticsText
    {
        get => _diagnosticsText;
        set => SetProperty(ref _diagnosticsText, value);
    }

    public string? ActiveSerial
    {
        get => _activeSerial;
        set => SetProperty(ref _activeSerial, value);
    }

    public ObservableCollection<string> Packages { get; } = [];

    public void ToggleDrawer() => IsDrawerOpen = !IsDrawerOpen;

    public void ToggleMicroBar() => IsMicroBarVisible = !IsMicroBarVisible;

    public void ToggleFullscreen() => IsFullscreen = !IsFullscreen;

    public void TogglePhoneScreenOff() => IsPhoneScreenOff = !IsPhoneScreenOff;

    public void ToggleDiagnostics() => IsDiagnosticsVisible = !IsDiagnosticsVisible;

    public void ToggleGameFilter() => IsGameFilterEnabled = !IsGameFilterEnabled;

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

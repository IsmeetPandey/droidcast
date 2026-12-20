using DroidCast.App;
using Xunit;

namespace DroidCast.Tests.App;

public sealed class MainViewModelTests
{
    [Fact]
    public void ShortcutToggles_FlipExpectedVisibilityAndPowerStates()
    {
        var vm = new MainViewModel();

        Assert.False(vm.IsDrawerOpen);
        vm.ToggleDrawer();
        Assert.True(vm.IsDrawerOpen);

        Assert.True(vm.IsMicroBarVisible);
        vm.ToggleMicroBar();
        Assert.False(vm.IsMicroBarVisible);

        Assert.False(vm.IsFullscreen);
        vm.ToggleFullscreen();
        Assert.True(vm.IsFullscreen);

        Assert.False(vm.IsPhoneScreenOff);
        vm.TogglePhoneScreenOff();
        Assert.True(vm.IsPhoneScreenOff);

        Assert.False(vm.IsDiagnosticsVisible);
        vm.ToggleDiagnostics();
        Assert.True(vm.IsDiagnosticsVisible);

        Assert.True(vm.IsGameFilterEnabled);
        vm.ToggleGameFilter();
        Assert.False(vm.IsGameFilterEnabled);
    }

    [Fact]
    public void StatusAndDiagnosticsText_RaisePropertyChanged()
    {
        var vm = new MainViewModel();
        var changedProperties = new List<string>();
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
            {
                changedProperties.Add(args.PropertyName);
            }
        };

        vm.StatusText = "USB connected: 8310cce2";
        vm.DiagnosticsText = "FPS 60.0 | Read 0.4ms | Dec 1.2ms | Pres 0.3ms";
        vm.ActiveSerial = "8310cce2";

        Assert.Contains(nameof(MainViewModel.StatusText), changedProperties);
        Assert.Contains(nameof(MainViewModel.DiagnosticsText), changedProperties);
        Assert.Contains(nameof(MainViewModel.ActiveSerial), changedProperties);
        Assert.Equal("USB connected: 8310cce2", vm.StatusText);
        Assert.Equal("FPS 60.0 | Read 0.4ms | Dec 1.2ms | Pres 0.3ms", vm.DiagnosticsText);
        Assert.Equal("8310cce2", vm.ActiveSerial);
    }

    [Fact]
    public void IsEffectiveMicroBarVisible_ReflectsMicroBarAndFullscreenState()
    {
        var vm = new MainViewModel();

        Assert.True(vm.IsMicroBarVisible);
        Assert.False(vm.IsFullscreen);
        Assert.True(vm.IsEffectiveMicroBarVisible);

        vm.ToggleFullscreen();
        Assert.True(vm.IsFullscreen);
        Assert.False(vm.IsEffectiveMicroBarVisible);

        vm.ToggleFullscreen();
        Assert.False(vm.IsFullscreen);
        Assert.True(vm.IsEffectiveMicroBarVisible);

        vm.ToggleMicroBar();
        Assert.False(vm.IsMicroBarVisible);
        Assert.False(vm.IsEffectiveMicroBarVisible);

        vm.ToggleFullscreen();
        Assert.True(vm.IsFullscreen);
        Assert.False(vm.IsEffectiveMicroBarVisible);

        vm.ToggleFullscreen();
        Assert.False(vm.IsFullscreen);
        Assert.False(vm.IsEffectiveMicroBarVisible);

        vm.ToggleMicroBar();
        Assert.True(vm.IsMicroBarVisible);
        Assert.True(vm.IsEffectiveMicroBarVisible);
    }

    [Fact]
    public void IsMicroBarVisibleAndIsFullscreen_RaisePropertyChangedForIsEffectiveMicroBarVisible()
    {
        var vm = new MainViewModel();
        var changedProperties = new List<string>();
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
            {
                changedProperties.Add(args.PropertyName);
            }
        };

        vm.IsMicroBarVisible = false;
        Assert.Equal(
            [nameof(MainViewModel.IsMicroBarVisible), nameof(MainViewModel.IsEffectiveMicroBarVisible)],
            changedProperties);

        changedProperties.Clear();
        vm.IsMicroBarVisible = false;
        Assert.Empty(changedProperties);

        vm.IsFullscreen = true;
        Assert.Equal(
            [nameof(MainViewModel.IsFullscreen), nameof(MainViewModel.IsEffectiveMicroBarVisible)],
            changedProperties);

        changedProperties.Clear();
        vm.IsFullscreen = true;
        Assert.Empty(changedProperties);

        vm.IsFullscreen = false;
        Assert.Equal(
            [nameof(MainViewModel.IsFullscreen), nameof(MainViewModel.IsEffectiveMicroBarVisible)],
            changedProperties);

        changedProperties.Clear();
        vm.IsMicroBarVisible = true;
        Assert.Equal(
            [nameof(MainViewModel.IsMicroBarVisible), nameof(MainViewModel.IsEffectiveMicroBarVisible)],
            changedProperties);
    }
}

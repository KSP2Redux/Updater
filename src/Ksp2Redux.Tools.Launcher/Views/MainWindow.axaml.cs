using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Ksp2Redux.Tools.Launcher.Controls;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.ViewModels.Settings;
using Ksp2Redux.Tools.Launcher.Views.Community;
using Ksp2Redux.Tools.Launcher.Views.Home;
using Ksp2Redux.Tools.Launcher.Views.Mods;
using Ksp2Redux.Tools.Launcher.Views.Settings;

namespace Ksp2Redux.Tools.Launcher.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        // Must call the generated InitializeComponent, not just AvaloniaXamlLoader.Load
        // directly: InitializeComponent also runs the NameScope.Find<T> calls that
        // populate every Name="..." field (ContentBackdropBlur, MainTabControl, Sidebar,
        // etc.). Loading the XAML without it still renders the UI fine, but leaves those
        // fields permanently null, so any code referencing them (e.g. the backdrop-blur
        // clip calculations below) silently no-ops.
        InitializeComponent();
        if (_isMac) ApplyMacChrome();
        Opened += (_, _) =>
        {
            ApplyNativeRoundedCorners();
            RestoreWindowPlacement();
            UpdateMaximizedState();
            RefreshBackdropClips();
            (DataContext as MainWindowViewModel)?.OnMainWindowOpened();
            // Created up front: a notification shown before the manager's template is applied is lost.
            _snackbars = new WindowNotificationManager(this) { Position = NotificationPosition.BottomCenter, MaxItems = 2 };
        };
        PositionChanged += (_, e) =>
        {
            if (WindowState == WindowState.Normal) _lastNormalPosition = e.Point;
        };
        Closing += OnClosing;
        TExtension.Service.LanguageChanged += (_, _) => Dispatcher.UIThread.Post(UpdateMaximizedState);

        // Which panel is "active" changes on every tab switch and every time Home's log
        // or Community's article shows/hides, none of which fire a single one-shot event
        // we can hook. Recomputing on every layout pass keeps it in sync regardless of
        // what caused the layout change.
        LayoutUpdated += (_, _) => RefreshBackdropClips();
        MainTabControl.PropertyChanged += (_, e) =>
        {
            if (e.Property == SelectingItemsControl.SelectedIndexProperty) Dispatcher.UIThread.Post(FadeInSelectedTab);
        };

        AddHandler(PointerMovedEvent, OnParallaxPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerExited += (_, _) => SetParallaxTarget(default);
        Deactivated += (_, _) => SetParallaxTarget(default);
    }

    private const double PARALLAX_EASING_PER_SECOND = 5;
    private const double PARALLAX_SETTLED = 0.0005;

    private Vector _parallaxTarget;
    private Vector _parallaxCurrent;
    private TimeSpan? _lastParallaxFrame;
    private bool _parallaxFrameRequested;

    private SettingsTabViewModel? _motionSource;
    internal InstallCleanupQueue? InstallCleanup { get; init; }
    internal Action? RetryInstallCleanup { get; init; }
    private bool _requestedCloseCleanup;
    private bool _waitingForCloseCleanup;

    // Patches rewrite game files in place and only roll back when they fail, not when the process is killed,
    // so the window stays open until the player cancels the install or it finishes.
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveWindowPlacement();
        if (e.CloseReason == WindowCloseReason.OSShutdown)
            return;
        if (DataContext is MainWindowViewModel { HomeTab.BlocksClosing: true } viewModel)
        {
            e.Cancel = true;
            _ = viewModel.HomeTab.ExplainCloseWhileBusyAsync();
            return;
        }
        if (!_requestedCloseCleanup)
        {
            _requestedCloseCleanup = true;
            RetryInstallCleanup?.Invoke();
        }
        if (InstallCleanup is { } queue && !queue.Completion.IsCompleted)
        {
            e.Cancel = true;
            if (!_waitingForCloseCleanup)
                _ = CloseAfterInstallCleanupAsync(queue);
        }
    }

    private async Task CloseAfterInstallCleanupAsync(InstallCleanupQueue queue)
    {
        _waitingForCloseCleanup = true;
        ShowSnackbar(TExtension.Service["Home.Cleanup.BeforeClose"]);
        await queue.DrainAsync();
        _waitingForCloseCleanup = false;
        Dispatcher.UIThread.Post(Close);
    }

    private bool ParallaxEnabled => _motionSource?.ParallaxMotion ?? true;

    /// <summary>
    /// Whether interface animations may run at all. Headless tests turn this off: their clock does
    /// not advance animations, so a transition there would never finish.
    /// </summary>
    internal static bool AnimationsSupported { get; set; } = true;

    private void OnMotionSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsTabViewModel.ParallaxMotion)) return;
        if (!ParallaxEnabled) SetParallaxTarget(default);
        UpdateMotion();
    }

    // Material 3's standard curve. The emphasized decelerate curve was tried first, but it puts most of
    // a fade into the first frame, so measured in the running app the tab only dipped to 84% opacity.
    internal static readonly Easing StandardEasing = new SplineEasing(0.2, 0, 0, 1);

    private static readonly Animation TabFadeIn = new()
    {
        Duration = TimeSpan.FromMilliseconds(250),
        Easing = StandardEasing,
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0d) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1d) } },
        },
    };

    // A fade only, with no slide: the frosted blur is a window-level layer clipped to the panel, so it
    // fades with the content but could not slide with it. Only the new tab exists while it runs, so
    // nothing ever sees two tabs at once.
    private void FadeInSelectedTab()
    {
        if (!Classes.Contains("motion") || MainTabControl.SelectedContent is not Animatable content) return;
        _ = TabFadeIn.RunAsync(content);
        _ = TabFadeIn.RunAsync(ContentBackdropBlur);
    }

    private WindowNotificationManager? _snackbars;

    /// <summary>
    /// Shows a short confirmation at the bottom of the window that goes away by itself: Material 3's
    /// snackbar. Only for things that already happened; anything needing a decision stays a dialog.
    /// </summary>
    public void ShowSnackbar(string message) =>
        _snackbars?.Show(new TextBlock { Text = message, Classes = { "snackbar" } }, NotificationType.Information, SNACKBAR_TIME);

    // Material 3 keeps a snackbar up for 4 to 10 seconds; these are a single short line.
    private static readonly TimeSpan SNACKBAR_TIME = TimeSpan.FromSeconds(4);

    // Avalonia does not expose the system's reduce-motion preference, so the Motion setting is the one
    // switch. Every interface animation is styled under Window.motion and goes when it is off.
    private void UpdateMotion() => Classes.Set("motion", AnimationsSupported && ParallaxEnabled);

    private void OnParallaxPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ParallaxEnabled) return;
        var size = Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0) return;
        var point = e.GetPosition(this);
        SetParallaxTarget(new Vector(
            Math.Clamp(point.X / size.Width * 2 - 1, -1, 1),
            Math.Clamp(point.Y / size.Height * 2 - 1, -1, 1)));
    }

    private void SetParallaxTarget(Vector target)
    {
        _parallaxTarget = target;
        RequestParallaxFrame();
    }

    private void RequestParallaxFrame()
    {
        if (_parallaxFrameRequested) return;
        _parallaxFrameRequested = true;
        RequestAnimationFrame(OnParallaxFrame);
    }

    private void OnParallaxFrame(TimeSpan time)
    {
        _parallaxFrameRequested = false;
        var seconds = _lastParallaxFrame is { } last ? Math.Min((time - last).TotalSeconds, 0.1) : 1.0 / 60;
        _lastParallaxFrame = time;

        var delta = _parallaxTarget - _parallaxCurrent;
        var settled = delta.Length < PARALLAX_SETTLED;
        _parallaxCurrent = settled
            ? _parallaxTarget
            : _parallaxCurrent + delta * (1 - Math.Exp(-PARALLAX_EASING_PER_SECOND * seconds));

        BackgroundLayers.Offset = _parallaxCurrent;
        ContentBackdropLayers.Offset = _parallaxCurrent;
        SidebarBackdropLayers.Offset = _parallaxCurrent;

        var launching = AdvanceLaunch(time);

        if (settled && !launching)
        {
            _lastParallaxFrame = null;
            return;
        }
        RequestParallaxFrame();
    }

    private readonly LaunchSequence _launch = new();
    private HomeTabViewModel? _launchSource;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_launchSource is not null)
        {
            _launchSource.GameLaunched -= OnGameLaunched;
            _launchSource.GameExited -= OnGameExited;
        }
        _launchSource = (DataContext as MainWindowViewModel)?.HomeTab;
        if (_launchSource is not null)
        {
            _launchSource.GameLaunched += OnGameLaunched;
            _launchSource.GameExited += OnGameExited;
        }

        if (_motionSource is not null) _motionSource.PropertyChanged -= OnMotionSettingChanged;
        _motionSource = (DataContext as MainWindowViewModel)?.SettingsTab;
        if (_motionSource is not null) _motionSource.PropertyChanged += OnMotionSettingChanged;
        UpdateMotion();
    }

    private void OnGameLaunched(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_launch.Launch()) RequestParallaxFrame();
    });

    private void OnGameExited(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_launch.GameExited()) RequestParallaxFrame();
    });

    private bool AdvanceLaunch(TimeSpan time)
    {
        var step = _launch.Advance(time.TotalSeconds);
        BackgroundLayers.SetLaunch(step.Time, step.Frame);
        ContentBackdropLayers.SetLaunch(step.Time, step.Frame);
        SidebarBackdropLayers.SetLaunch(step.Time, step.Frame);
        return step.Animating;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            UpdateMaximizedState();
        }
        else if (change.Property == ClientSizeProperty && WindowState == WindowState.Normal)
        {
            _lastNormalSize = ClientSize;
        }
    }

    // The size/position to persist must be the NORMAL bounds even when the window closes
    // maximized or minimized - saving the maximized rect would make restore-from-maximized
    // snap to a full-screen-sized "normal" window.
    private PixelPoint _lastNormalPosition;
    private Size _lastNormalSize;

    private readonly bool _isMac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

    // Native traffic lights replace the drawn caption buttons and resize grips on macOS.
    private void ApplyMacChrome()
    {
        WindowDecorations = WindowDecorations.Full;
        MinimizeButton.IsVisible = false;
        MaximizeButton.IsVisible = false;
        CloseButton.IsVisible = false;
    }

    private void RestoreWindowPlacement()
    {
        _lastNormalPosition = Position;
        _lastNormalSize = ClientSize;

        if (DataContext is not MainWindowViewModel vm) return;
        var workingAreas = Screens.All.Select(s => s.WorkingArea).ToList();
        var placement = vm.GetRestoredWindowPlacement(workingAreas, MinWidth, MinHeight);
        if (placement is null) return;

        Position = new PixelPoint(placement.X, placement.Y);
        Width = placement.Width;
        Height = placement.Height;
        _lastNormalPosition = Position;
        _lastNormalSize = new Size(placement.Width, placement.Height);
        if (placement.IsMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SaveWindowPlacement()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var normal = WindowState == WindowState.Normal;
        var position = normal ? Position : _lastNormalPosition;
        var size = normal ? ClientSize : _lastNormalSize;
        vm.SaveWindowPlacement(new WindowPlacement
        {
            X = position.X,
            Y = position.Y,
            Width = size.Width,
            Height = size.Height,
            IsMaximized = WindowState == WindowState.Maximized
        });
    }

    // The red 2px frame deliberately stays in every state (brand signature); only the
    // corner rounding drops at maximize, since the OS squares the window anyway and a
    // rounded clip would leave black notches at the screen edges.
    private void UpdateMaximizedState()
    {
        var maximized = WindowState == WindowState.Maximized;
        OuterFrame?.Classes.Set("maximized", maximized);
        InnerChrome?.Classes.Set("maximized", maximized);
        this.FindControl<Border>("TitleBar")?.Classes.Set("maximized", maximized);
        if (ResizeGrips is not null) ResizeGrips.IsVisible = !maximized && !_isMac;
        if (MaximizeGlyph is not null) MaximizeGlyph.Text = maximized ? "❐" : "◻";
        if (MaximizeButton is not null)
        {
            ToolTip.SetTip(MaximizeButton, TExtension.Service[maximized ? "Window.Restore.Tooltip" : "Window.Maximize.Tooltip"]);
        }
    }

    private void RefreshBackdropClips()
    {
        UpdateContentBackdropClip();
        UpdateSidebarBackdropClip();
    }

    private void UpdateContentBackdropClip()
    {
        if (ContentBackdropBlur is null) return;

        // Deriving the panel's rect from MainTabControl.Bounds minus an assumed margin
        // used to drift out of sync with reality: the Fluent TabControl template adds
        // its own TabItemMargin padding (and the header row's height) on top of that,
        // so the computed clip ended up larger than the panel's actual rendered bounds
        // and the blur bled past its border. Reading the active panel's own Bounds
        // directly sidesteps needing to know any of that.
        var panel = GetActiveGlassPanel();
        if (panel is null || panel.Bounds.Width <= 0 || panel.Bounds.Height <= 0) return;

        var transform = panel.TransformToVisual(ContentBackdropBlur);
        if (transform is null) return;

        var topLeft = transform.Value.Transform(new Point(0, 0));
        var rect = new Rect(topLeft, panel.Bounds.Size);

        ContentBackdropBlur.Clip = new RectangleGeometry(rect, RadiusLarge, RadiusLarge);
    }

    private Border? GetActiveGlassPanel() => MainTabControl?.SelectedIndex switch
    {
        MainWindowViewModel.HomeTabId => this.FindControl<HomeTabView>("HomeView")?.GlassPanelBorder,
        MainWindowViewModel.CommunityTabId => this.FindControl<CommunityTabView>("CommunityView")?.GlassPanelBorder,
        MainWindowViewModel.ModsTabId => this.FindControl<ModsTabView>("ModsView")?.GlassPanelBorder,
        MainWindowViewModel.SettingsTabId => this.FindControl<SettingsTabView>("SettingsView")?.GlassPanelBorder,
        _ => null
    };

    private void UpdateSidebarBackdropClip()
    {
        if (SidebarBackdropBlur is null) return;
        var newsPanel = Sidebar?.NewsPanelBorder;
        if (newsPanel is null || newsPanel.Bounds.Width <= 0 || newsPanel.Bounds.Height <= 0) return;

        var transform = newsPanel.TransformToVisual(SidebarBackdropBlur);
        if (transform is null) return;

        var topLeft = transform.Value.Transform(new Point(0, 0));
        var rect = new Rect(topLeft, newsPanel.Bounds.Size);

        SidebarBackdropBlur.Clip = new RectangleGeometry(rect, RadiusLarge, RadiusLarge);
    }

    private double RadiusLarge =>
        this.TryFindResource("RadiusLarge", out var radiusValue) && radiusValue is CornerRadius cornerRadius
            ? cornerRadius.TopLeft
            : 12;

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximized();
            return;
        }

        BeginMoveDrag(e);
    }

    private void ResizeGrip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is not Control { Tag: string tag } || !Enum.TryParse<WindowEdge>(tag, out var edge)) return;
        BeginResizeDrag(edge, e);
    }

    private void Minimize_Click(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object? sender, RoutedEventArgs e)
    {
        ToggleMaximized();
    }

    private void ToggleMaximized()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void SteamIndicator_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || sender is not Control indicator) return;

        if (viewModel.SettingsTab.IsSteamConnected)
        {
            FlyoutBase.ShowAttachedFlyout(indicator);
        }
        else
        {
            viewModel.SettingsTab.ConnectSteamCommand.Execute(null);
        }
    }

    private void Close_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ApplyNativeRoundedCorners()
    {
        IPlatformHandle? handle = TryGetPlatformHandle();
        if (handle is null || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        // Only allowed here because it is not important for testing (and because services are not accessible from views)
        // this method could be moved to the ViewModel and use IOperatingSystemService instead
#pragma warning disable RS0030
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
#pragma warning restore RS0030
        {
            var preference = (int)DwmWindowCornerPreference.Round;
            _ = DwmSetWindowAttribute(
                handle.Handle,
                DWMWA_WINDOW_CORNER_PREFERENCE,
                ref preference,
                Marshal.SizeOf<int>());
        }
    }

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static safe extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int pvAttribute, int cbAttribute);

    private enum DwmWindowCornerPreference
    {
        Default = 0,
        DoNotRound = 1,
        Round = 2,
        RoundSmall = 3
    }
}

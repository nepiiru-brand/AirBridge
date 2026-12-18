using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AirBridge.App.Services;

namespace AirBridge.App;

public partial class VideoWindow : Window
{
    private static readonly TimeSpan BoundsAnimationDuration = TimeSpan.FromMilliseconds(320);
    private const double MinWindowWidth = 360;
    private const double MinWindowHeight = 240;

    private Storyboard? _boundsAnimation;
    private Rect _windowedBounds = new(0, 0, 960, 600);
    private bool _isFullscreen;
    private bool _allowClose;

    public VideoWindow()
    {
        InitializeComponent();

        Video.HandleCreated += (_, _) =>
        {
            Video.SetNativeVisible(false);
            VideoHandleCreated?.Invoke(this, EventArgs.Empty);
        };
        SourceInitialized += (_, _) => ThemeManager.ApplyWindowChrome(this);
        PreviewKeyDown += VideoWindow_PreviewKeyDown;
        Closing += VideoWindow_Closing;
    }

    public event Action? CloseRequested;

    public event EventHandler? VideoHandleCreated;

    public IntPtr VideoHandle => Video.Handle;

    public bool IsPresenting { get; private set; }

    public bool IsFullscreen => _isFullscreen;

    /// <summary>
    /// Creates the native video host at startup while keeping the window
    /// completely off-screen.  The HWND must exist before the engine starts,
    /// but no part of the video window may cover the compact main window.
    /// </summary>
    public void PrepareForStartup()
    {
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = false;
        WindowState = WindowState.Normal;
        Left = -10000;
        Top = -10000;
        Width = 1;
        Height = 1;

        if (!IsVisible)
        {
            Show();
        }

        Park();
    }

    public void ShowVideo()
    {
        _windowedBounds = GetDefaultWindowedBounds();
        IsPresenting = true;

        if (!IsVisible)
        {
            Show();
        }

        ShowInTaskbar = true;
        ShowActivated = false;
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = false;
        _isFullscreen = false;
        ApplyFullscreenChrome();
        SetWindowBounds(_windowedBounds);
        Video.SetNativeVisible(true);

        Activate();
        Focus();
    }

    public void HideVideo(bool animated, Action? completed = null)
    {
        if (!IsPresenting)
        {
            Park();
            completed?.Invoke();
            return;
        }

        IsPresenting = false;
        Video.SetNativeVisible(false);

        void Finish()
        {
            Park();
            completed?.Invoke();
        }

        // No shrink animation from windowed mode: the window is already at
        // its resting size, so park it immediately instead of showing an
        // empty frame for the animation duration.
        if (animated && _isFullscreen && IsVisible)
        {
            var from = GetWindowBounds();
            var to = _windowedBounds;
            AnimateWindowBounds(from, to, Finish);
        }
        else
        {
            Finish();
        }
    }

    public void SetStatus(string title, string subtitle, string brushKey)
    {
        VideoStatusText.Text = title;
        VideoSubStatusText.Text = subtitle;
        VideoDot.Fill = TryFindResource(brushKey) as Brush
                       ?? TryFindResource("MutedBrush") as Brush
                       ?? Brushes.Gray;
    }

    public void SetResolution(int width, int height)
    {
        VideoResolutionText.Text = width > 0 && height > 0
            ? $"{width} × {height}"
            : "";
    }

    public void ClearResolution()
    {
        VideoResolutionText.Text = "";
    }

    public void ToggleFullscreen()
    {
        if (!IsPresenting)
        {
            return;
        }

        if (_isFullscreen)
        {
            ExitFullscreen(animated: true);
        }
        else
        {
            EnterFullscreen(animated: true);
        }
    }

    public void Shutdown()
    {
        _allowClose = true;
        Video.SetNativeVisible(false);
        if (IsVisible)
        {
            Close();
        }
    }

    public void Park()
    {
        IsPresenting = false;
        Video.SetNativeVisible(false);
        _isFullscreen = false;
        Topmost = false;
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Left = -10000;
        Top = -10000;
        Width = 1;
        Height = 1;
        ApplyFullscreenChrome();
    }

    private void EnterFullscreen(bool animated)
    {
        if (_isFullscreen)
        {
            return;
        }

        // Remember where the user left the windowed view so exiting
        // fullscreen returns to the same position.
        var current = GetWindowBounds();
        if (current.Width >= MinWindowWidth && current.Height >= MinWindowHeight)
        {
            _windowedBounds = current;
        }

        _isFullscreen = true;
        Topmost = true;
        ApplyFullscreenChrome();
        Activate();
        Focus();

        var from = GetWindowBounds();
        var target = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        if (animated && IsVisible && from.Width > 1 && from.Height > 1)
        {
            AnimateWindowBounds(from, target, null);
        }
        else
        {
            SetWindowBounds(target);
        }
    }

    private void ExitFullscreen(bool animated)
    {
        if (!_isFullscreen)
        {
            return;
        }

        _isFullscreen = false;
        Topmost = false;
        ApplyFullscreenChrome();

        var from = GetWindowBounds();
        var target = _windowedBounds;
        if (target.Width < MinWindowWidth || target.Height < MinWindowHeight)
        {
            target = new Rect(
                (SystemParameters.PrimaryScreenWidth - 960) / 2,
                (SystemParameters.PrimaryScreenHeight - 600) / 2,
                960,
                600);
        }

        if (animated && IsVisible && from.Width > 1 && from.Height > 1)
        {
            AnimateWindowBounds(from, target, null);
        }
        else
        {
            SetWindowBounds(target);
        }
    }

    private void ApplyFullscreenChrome()
    {
        // In fullscreen the video must fill the whole screen with no WPF UI
        // on top of it.  The top bar is only shown in windowed mode.
        TopBar.Visibility = _isFullscreen ? Visibility.Collapsed : Visibility.Visible;
        TopBarRow.Height = _isFullscreen ? new GridLength(0) : new GridLength(40);

        FullscreenButton.Content = _isFullscreen ? "全画面を終了" : "全画面";
        FullscreenButton.ToolTip = _isFullscreen
            ? "Esc または F11 で全画面を終了"
            : "全画面表示（F11）";
    }

    private static Rect GetDefaultWindowedBounds()
    {
        var area = SystemParameters.WorkArea;
        var width = Math.Min(960, Math.Max(MinWindowWidth, area.Width - 80));
        var height = Math.Min(600, Math.Max(MinWindowHeight, area.Height - 80));
        var left = area.Left + Math.Max(0, (area.Width - width) / 2);
        var top = area.Top + Math.Max(0, (area.Height - height) / 2);
        return new Rect(left, top, width, height);
    }

    private Rect GetWindowBounds()
    {
        if (WindowState == WindowState.Normal)
        {
            var width = ActualWidth > 0 ? ActualWidth : Width;
            var height = ActualHeight > 0 ? ActualHeight : Height;
            var left = double.IsNaN(Left) ? 0 : Left;
            var top = double.IsNaN(Top) ? 0 : Top;
            return new Rect(left, top, width, height);
        }

        var restore = RestoreBounds;
        return restore.Width > 0 && restore.Height > 0
            ? restore
            : new Rect(Left, Top, Width, Height);
    }

    private void SetWindowBounds(Rect bounds)
    {
        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;
    }

    private void AnimateWindowBounds(Rect from, Rect to, Action? completed)
    {
        _boundsAnimation?.Stop(this);
        _boundsAnimation = null;

        // Set the final values first; the animations run from the previous
        // bounds to these values and then release the animated properties.
        SetWindowBounds(to);

        var storyboard = new Storyboard();
        AddWindowAnimation(storyboard, Window.LeftProperty, from.Left, to.Left);
        AddWindowAnimation(storyboard, Window.TopProperty, from.Top, to.Top);
        AddWindowAnimation(storyboard, Window.WidthProperty, from.Width, to.Width);
        AddWindowAnimation(storyboard, Window.HeightProperty, from.Height, to.Height);

        storyboard.Completed += (_, _) =>
        {
            _boundsAnimation = null;
            // Re-apply the final bounds.  WPF can occasionally drop a
            // dimension when the window was not active while the storyboard
            // started (for example when invoked through UI Automation).
            SetWindowBounds(to);
            completed?.Invoke();
        };

        _boundsAnimation = storyboard;
        storyboard.Begin(this, true);
    }

    private void AddWindowAnimation(Storyboard storyboard, DependencyProperty property,
        double from, double to)
    {
        var animation = new DoubleAnimation(from, to, BoundsAnimationDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        Storyboard.SetTarget(animation, this);
        Storyboard.SetTargetProperty(animation, new PropertyPath(property));
        storyboard.Children.Add(animation);
    }

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isFullscreen || IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The mouse button was released before the drag started.
        }
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Button)
            {
                return true;
            }
            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseRequested?.Invoke();
    }

    private void VideoWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_isFullscreen)
            {
                ExitFullscreen(animated: true);
            }
            else
            {
                CloseRequested?.Invoke();
            }
            e.Handled = true;
        }
    }

    private void VideoWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        CloseRequested?.Invoke();
    }
}

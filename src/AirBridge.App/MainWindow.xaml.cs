using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AirBridge.App.Services;
using AirBridge.Core.Dacp;
using AirBridge.Core.Models;
using NAudio.CoreAudioApi;

namespace AirBridge.App;

public partial class MainWindow : Window
{
    private readonly Queue<string> _logLines = new();
    private AirBridgeEngine? _engine;
    private DacpController? _dacp;
    private SmtcService? _smtc;
    private VideoWindow? _videoWindow;
    private bool _isRunning;
    private bool _transportBusy;
    private bool _isPaused;
    private PlaybackState _playbackState = PlaybackState.Idle;
    private bool _startPending;
    private bool _suppressVolume;
    private bool _videoActive;
    private bool _videoPresentationActive;
    private ClientInfo? _client;
    private string _appliedReceiverName = "AirBridge";
    private bool _appliedAppendHostname = true;
    private NowPlaying _nowPlaying = new();
    private DateTime _lastArtworkAtUtc = DateTime.MinValue;
    private static readonly TimeSpan ArtworkGracePeriod = TimeSpan.FromSeconds(5);
    private double _lastProgressDuration;
    private SavedSettings _settings = new();
    private string _statusBrushKey = "MutedBrush";
    private string _videoStatusTitle = "待機中";
    private string _videoStatusSubtitle = "AirPlay 接続を待っています";
    private string _videoStatusBrushKey = "MutedBrush";
    private bool _themeReady;

    public MainWindow()
    {
        InitializeComponent();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        PinModeCombo.SelectionChanged += PinModeCombo_SelectionChanged;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        SourceInitialized += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this);
            InitializeSmtc();
        };

        ThemeCombo.ItemsSource = ThemeCatalog.All;

        try
        {
            VersionText.Text = $"v{AirBridgeEngine.Version}";
        }
        catch
        {
            VersionText.Text = "v0.1.0";
        }

        _videoWindow = new VideoWindow();
        _videoWindow.CloseRequested += () => HideVideoPresentation(animated: true);
        _videoWindow.VideoHandleCreated += (_, _) =>
        {
            if (_startPending)
            {
                _startPending = false;
                StartEngine();
            }
            else if (_engine != null && _videoWindow != null)
            {
                _engine.SetWindowHandle(_videoWindow.VideoHandle);
            }
        };

        UpdateVolumeLabel(VolumeSlider.Value);
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _settings = SettingsStore.Load();
        ReceiverNameBox.Text = string.IsNullOrWhiteSpace(_settings.ReceiverName)
            ? "AirBridge"
            : _settings.ReceiverName;
        AppendHostnameCheckBox.IsChecked = _settings.AppendHostname;
        PortBox.Text = (_settings.Port is >= 1024 and <= 65535 ? _settings.Port : 7000).ToString();
        HlsCheckBox.IsChecked = _settings.HlsEnabled;
        PinModeCombo.SelectedIndex = Math.Clamp(_settings.PinMode, 0, 2);
        NoHoldCheckBox.IsChecked = _settings.NoHold;
        AutoStartCheckBox.IsChecked = _settings.AutoStart;
        VolumeSlider.Value = Math.Clamp(_settings.Volume, 0, 100);

        _themeReady = false;
        ThemeManager.Apply(_settings.ThemeId);
        ThemeCombo.SelectedValue = ThemeManager.Current.Id;
        _themeReady = true;
        ThemeManager.ApplyWindowChrome(this);

        PopulateAudioDevices(_settings.AudioDeviceId);
        UpdateNamePreview();
        ApplyState(PlaybackState.Idle);

        try
        {
            _videoWindow?.PrepareForStartup();
        }
        catch (Exception ex)
        {
            AppendLog($"映像ウィンドウの準備に失敗しました: {ex.Message}");
        }

        if (AutoStartCheckBox.IsChecked == true)
        {
            _startPending = true;
            SetFooter("映像ウィンドウを準備しています…");
            if (_videoWindow?.VideoHandle is { } handle && handle != IntPtr.Zero)
            {
                _startPending = false;
                StartEngine();
            }
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveSettings();
        _smtc?.Dispose();
        _smtc = null;
        _dacp?.Dispose();
        _dacp = null;
        _engine?.Dispose();
        _engine = null;
        _isRunning = false;
        _videoWindow?.Shutdown();
    }

    private void InitializeSmtc()
    {
        if (_smtc != null)
        {
            return;
        }

        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var smtc = new SmtcService(handle, Dispatcher);
            smtc.PlayRequested += () => _ = SendTransportCommandAsync(DacpCommand.Play);
            smtc.PauseRequested += () => _ = SendTransportCommandAsync(DacpCommand.Pause);
            smtc.NextRequested += () => _ = SendTransportCommandAsync(DacpCommand.Next);
            smtc.PreviousRequested += () => _ = SendTransportCommandAsync(DacpCommand.Previous);
            _smtc = smtc;
            NativeLog.Write("SMTC initialized");
            AppendLog("Windows のメディアコントロールと連携しました");
        }
        catch (Exception ex)
        {
            NativeLog.Write($"SMTC initialization failed: {ex.Message}");
            AppendLog($"Windows のメディアコントロールを初期化できませんでした: {ex.Message}");
        }
    }

    private void PopulateAudioDevices(string? selectedId)
    {
        AudioDeviceCombo.Items.Clear();
        AudioDeviceCombo.Items.Add(new AudioDevice { Id = "", Name = "既定のオーディオデバイス" });

        AudioDevice? selected = null;
        try
        {
            var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var item = new AudioDevice
                    {
                        Id = device.ID,
                        Name = device.FriendlyName,
                    };
                    AudioDeviceCombo.Items.Add(item);
                    if (!string.IsNullOrEmpty(selectedId) && item.Id == selectedId)
                    {
                        selected = item;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"オーディオデバイスの列挙に失敗しました: {ex.Message}");
        }

        AudioDeviceCombo.SelectedItem = selected ?? AudioDeviceCombo.Items[0];
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
        {
            StopEngine();
        }
        else
        {
            StartEngine();
        }
    }

    private void StartEngine()
    {
        if (_isRunning)
        {
            return;
        }

        if (_videoWindow == null || _videoWindow.VideoHandle == IntPtr.Zero)
        {
            _startPending = true;
            SetFooter("映像ウィンドウを準備しています…");
            return;
        }

        var name = ReceiverNameBox.Text.Trim();
        if (name.Length == 0)
        {
            ShowStartError("デバイス名を入力してください。");
            return;
        }

        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port < 1024 || port > 65535)
        {
            ShowStartError("ポートは 1024〜65535 の範囲で指定してください。");
            return;
        }

        var pinMode = (PinMode)Math.Clamp(PinModeCombo.SelectedIndex, 0, 2);
        if (pinMode == PinMode.Password && PasswordInput.Password.Length < 4)
        {
            ShowStartError("パスワードは4文字以上で入力してください。");
            return;
        }

        var settings = new ReceiverSettings
        {
            ReceiverName = name,
            AppendHostname = AppendHostnameCheckBox.IsChecked == true,
            Port = port,
            AudioDeviceId = (AudioDeviceCombo.SelectedItem as AudioDevice)?.Id is { Length: > 0 } id
                ? id
                : null,
            HlsEnabled = HlsCheckBox.IsChecked == true,
            PinMode = pinMode,
            Password = PasswordInput.Password,
            NoHold = NoHoldCheckBox.IsChecked == true,
            VolumeDb = SliderToDb(VolumeSlider.Value),
        };

        var engine = new AirBridgeEngine();
        var dacp = new DacpController(message =>
        {
            NativeLog.Write(message);
            Dispatch(() => AppendLog(message));
        });
        dacp.AvailabilityChanged += _ => Dispatch(UpdateTransportPanel);
        engine.StateChanged += state => Dispatch(() => ApplyState(state));
        engine.ClientConnected += client => Dispatch(() => ApplyClient(client));
        engine.MetadataChanged += metadata => Dispatch(() => ApplyMetadata(metadata));
        engine.ArtworkChanged += artwork => Dispatch(() => ApplyArtwork(artwork));
        engine.ProgressChanged += (position, duration) => Dispatch(() => ApplyProgress(position, duration));
        engine.VolumeChanged += (db, _) => Dispatch(() => ApplyRemoteVolume(db));
        engine.PinRequired += pin => Dispatch(() => ApplyPin(pin));
        engine.VideoSizeChanged += (width, height) => Dispatch(() => ApplyVideoSize(width, height));
        engine.ErrorOccurred += (code, message) => Dispatch(() => ShowRuntimeError(code, message));
        engine.LogReceived += (level, message) => Dispatch(() => AppendNativeLog(level, message));
        engine.DacpTokensChanged += (dacpId, activeRemote) =>
            Dispatch(() => dacp.SetTokens(dacpId, activeRemote));

        try
        {
            _videoWindow.Park();
            engine.Initialize(settings);
            engine.SetWindowHandle(_videoWindow.VideoHandle);
            engine.SetVolume(settings.VolumeDb);
            engine.Start();
        }
        catch (DllNotFoundException)
        {
            dacp.Dispose();
            engine.Dispose();
            ShowStartError("airbridge_core.dll が見つかりません。native エンジンをビルドして配置してください。");
            return;
        }
        catch (BadImageFormatException)
        {
            dacp.Dispose();
            engine.Dispose();
            ShowStartError("airbridge_core.dll のアーキテクチャが一致しません（x64 が必要です）。");
            return;
        }
        catch (Exception ex)
        {
            dacp.Dispose();
            engine.Dispose();
            ShowStartError($"エンジンの起動に失敗しました: {ex.Message}");
            return;
        }

        _dacp?.Dispose();
        _dacp = dacp;
        _engine = engine;
        _isRunning = true;
        _appliedReceiverName = name;
        _appliedAppendHostname = settings.AppendHostname;
        _videoActive = false;
        _videoPresentationActive = false;
        _client = null;
        _nowPlaying = new NowPlaying();
        ClearPin();
        SaveSettings();
        ApplyRunningUi(true);
        ApplyState(PlaybackState.Idle);
        var displayName = BuildDisplayName(name, settings.AppendHostname);
        SetFooter($"「{displayName}」で待機中（port {port}）");
        AppendLog($"エンジンを開始しました（{displayName}, port {port}）");
    }

    private void StopEngine()
    {
        var engine = _engine;
        var dacp = _dacp;
        _engine = null;
        _dacp = null;
        _isRunning = false;

        if (engine != null)
        {
            try
            {
                engine.Stop();
            }
            catch (Exception ex)
            {
                AppendLog($"停止処理でエラー: {ex.Message}");
            }
            finally
            {
                engine.Dispose();
            }
        }

        dacp?.Dispose();

        _videoActive = false;
        HideVideoPresentation(animated: true);
        _client = null;
        ClearPin();
        SaveSettings();
        ApplyRunningUi(false);
        ApplyState(PlaybackState.Idle);
        UpdateTransportPanel();
        AppendLog("エンジンを停止しました");
    }

    private void ApplyRunningUi(bool running)
    {
        StartButton.Content = running ? "停止" : "開始";
        StartButton.Style = (Style)FindResource(running ? "DangerButton" : "PrimaryButton");

        ReceiverNameBox.IsEnabled = true;
        AppendHostnameCheckBox.IsEnabled = true;
        PortBox.IsEnabled = !running;
        HlsCheckBox.IsEnabled = !running;
        PinModeCombo.IsEnabled = !running;
        PasswordInput.IsEnabled = !running;
        NoHoldCheckBox.IsEnabled = !running;
        AudioDeviceCombo.IsEnabled = !running;
        AutoStartCheckBox.IsEnabled = !running;

        UpdateNamePreview();
    }

    private void ReceiverNameBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateNamePreview();
    }

    private void ReceiverNameOption_Changed(object sender, RoutedEventArgs e)
    {
        UpdateNamePreview();
    }

    private void ApplyNameButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRunning || !IsNameDirty())
        {
            return;
        }

        var name = ReceiverNameBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "デバイス名を入力してください。", "AirBridge",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_client != null || PinPanel.Visibility == Visibility.Visible)
        {
            var result = MessageBox.Show(this,
                "名前を変更すると、接続中の AirPlay セッションが切断されます。\nレシーバーを再起動して適用しますか？",
                "AirBridge", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
            {
                return;
            }
        }

        StopEngine();
        StartEngine();
    }

    private bool IsNameDirty()
    {
        return _isRunning &&
               (ReceiverNameBox.Text.Trim() != _appliedReceiverName ||
                (AppendHostnameCheckBox.IsChecked == true) != _appliedAppendHostname);
    }

    private void UpdateNamePreview()
    {
        if (ReceiverNameBox == null || AppendHostnameCheckBox == null ||
            ReceiverNamePreview == null || ApplyNameButton == null || StartHint == null)
        {
            return;
        }

        var name = ReceiverNameBox.Text.Trim();
        var appendHostname = AppendHostnameCheckBox.IsChecked == true;
        ReceiverNamePreview.Text = $"AirPlay メニュー表示名: {BuildDisplayName(name, appendHostname)}";

        var dirty = IsNameDirty();
        ApplyNameButton.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;

        if (_isRunning)
        {
            StartHint.Text = dirty
                ? "変更を反映するには「再起動して適用」を押してください。接続中の場合は切断されます。"
                : $"AirPlay メニューに「{BuildDisplayName(_appliedReceiverName, _appliedAppendHostname)}」が表示されています。";
        }
        else
        {
            StartHint.Text = "開始すると、同じネットワーク上の Apple デバイスから選択できます。";
        }
    }

    private static string BuildDisplayName(string name, bool appendHostname)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "（デバイス名を入力）";
        }

        return appendHostname ? $"{name}@{Environment.MachineName}" : name;
    }

    private void ThemeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_themeReady || ThemeCombo.SelectedValue is not string themeId)
        {
            return;
        }

        ThemeManager.Apply(themeId);
        ThemeManager.ApplyWindowChrome(this);
        StatusDot.Fill = (Brush)FindResource(_statusBrushKey);
        _videoWindow?.SetStatus(_videoStatusTitle, _videoStatusSubtitle, _videoStatusBrushKey);
        SaveSettings();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        OpenSettings();
    }

    private void CloseSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        CloseSettings();
    }

    private void ShowVideoButton_Click(object sender, RoutedEventArgs e)
    {
        ShowVideoPresentation(autoFullscreen: true);
    }

    private void OpenSettings()
    {
        if (_videoPresentationActive)
        {
            return;
        }

        SettingsOverlay.Visibility = Visibility.Visible;
        SettingsScroll.ScrollToTop();
    }

    private void CloseSettings()
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                CloseSettings();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.F11 && _videoPresentationActive)
        {
            _videoWindow?.ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _videoPresentationActive)
        {
            HideVideoPresentation(animated: true);
            e.Handled = true;
        }
    }

    private void ShowVideoPresentation(bool autoFullscreen)
    {
        if (!_videoActive)
        {
            return;
        }

        if (_videoPresentationActive)
        {
            if (autoFullscreen && _videoWindow is { IsFullscreen: false })
            {
                _videoWindow.ToggleFullscreen();
            }
            return;
        }

        CloseSettings();
        _videoPresentationActive = true;
        ShowVideoButton.Visibility = Visibility.Collapsed;
        _videoWindow?.ShowVideo(GetMainWindowBounds(), autoFullscreen);
    }

    private void HideVideoPresentation(bool animated)
    {
        if (!_videoPresentationActive)
        {
            ShowVideoButton.Visibility = _videoActive ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        _videoPresentationActive = false;
        ShowVideoButton.Visibility = _videoActive ? Visibility.Visible : Visibility.Collapsed;
        _videoWindow?.HideVideo(animated);
    }

    private Rect GetMainWindowBounds()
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
            : new Rect(0, 0, 600, 720);
    }

    private void ApplyState(PlaybackState state)
    {
        if (_isRunning == false && state != PlaybackState.Idle)
        {
            return;
        }

        if (state == PlaybackState.Audio && _videoActive)
        {
            // Audio metadata can arrive during a video session; keep the video visible.
            return;
        }

        var enteredAudio = state == PlaybackState.Audio && _playbackState != PlaybackState.Audio;
        _playbackState = state;
        if (enteredAudio)
        {
            _isPaused = false;
        }

        switch (state)
        {
            case PlaybackState.Idle:
                _videoActive = false;
                HideVideoPresentation(animated: true);
                ClearPin();
                ClearNowPlayingUi();
                SetStatus("待機中", "MutedBrush");
                SetFooter("待機中");
                UpdateVideoStatus("待機中", "AirPlay 接続を待っています", "MutedBrush");
                _videoWindow?.ClearResolution();
                ModeText.Text = "モード: —";
                break;

            case PlaybackState.Connected:
                _videoActive = false;
                HideVideoPresentation(animated: true);
                SetStatus("接続済み", "SuccessBrush");
                SetFooter(_client?.Name is { Length: > 0 } clientName
                    ? $"{clientName} が接続しました"
                    : "Apple デバイスが接続しました");
                UpdateVideoStatus("接続済み", "オーディオまたは画面を送信してください", "SuccessBrush");
                _videoWindow?.ClearResolution();
                ModeText.Text = "モード: 接続済み";
                break;

            case PlaybackState.Audio:
                SetStatus("オーディオ", "AccentBrush");
                SetFooter("オーディオを再生中");
                UpdateVideoStatus("オーディオ", "映像なしで再生中", "AccentBrush");
                _videoWindow?.ClearResolution();
                ModeText.Text = "モード: オーディオ";
                break;

            case PlaybackState.Mirroring:
                _videoActive = true;
                SetStatus("ミラーリング", "AccentBrush");
                SetFooter("画面をミラーリング中");
                UpdateVideoStatus("ミラーリング", "画面を表示しています", "AccentBrush");
                ShowVideoPresentation(autoFullscreen: true);
                ModeText.Text = "モード: 画面ミラーリング";
                break;

            case PlaybackState.Hls:
                _videoActive = true;
                // HLS (YouTube app) does not provide DMAP metadata, so clear
                // any audio track left over from the previous session.
                ClearNowPlayingUi();
                SetStatus("ビデオ", "AccentBrush");
                SetFooter("HLS ビデオを再生中");
                UpdateVideoStatus("ビデオ", "HLS ビデオを再生中", "AccentBrush");
                ShowVideoPresentation(autoFullscreen: true);
                ModeText.Text = "モード: HLS ビデオ";
                break;
        }

        UpdateTransportPanel();
    }

    private void UpdateVideoStatus(string title, string subtitle, string brushKey)
    {
        _videoStatusTitle = title;
        _videoStatusSubtitle = subtitle;
        _videoStatusBrushKey = brushKey;
        _videoWindow?.SetStatus(title, subtitle, brushKey);
    }

    private void ApplyClient(ClientInfo client)
    {
        _client = client;
        var name = string.IsNullOrWhiteSpace(client.Name) ? "不明なデバイス" : client.Name;
        SetFooter($"{name} が接続しました");
        if (PinPanel.Visibility != Visibility.Visible)
        {
            SetStatus("接続済み", "SuccessBrush");
        }
    }

    private void ClearNowPlayingUi()
    {
        _nowPlaying = new NowPlaying();
        TrackTitle.Text = "—";
        TrackArtist.Text = "";
        ClearArtwork();
        _lastProgressDuration = 0;
        Progress.Value = 0;
        PositionText.Text = "0:00";
        DurationText.Text = "0:00";
        _smtc?.ClearMetadata();
    }

    private void ApplyMetadata(NowPlaying metadata)
    {
        var titleChanged = !string.Equals(_nowPlaying.Title, metadata.Title, StringComparison.Ordinal);
        _nowPlaying.Title = metadata.Title;
        _nowPlaying.Artist = metadata.Artist;
        _nowPlaying.Album = metadata.Album;

        TrackTitle.Text = string.IsNullOrWhiteSpace(metadata.Title) ? "—" : metadata.Title;
        TrackArtist.Text = metadata.Artist ?? "";

        if (string.IsNullOrWhiteSpace(metadata.Title))
        {
            ClearArtwork();
        }
        else if (titleChanged &&
                 DateTime.UtcNow - _lastArtworkAtUtc > ArtworkGracePeriod)
        {
            // iOS sometimes sends the new cover art just before the track
            // metadata.  Only discard artwork that is clearly from the
            // previous track; otherwise the fresh image would be cleared and
            // would never be sent again for this track.
            ClearArtwork();
        }

        if (_isRunning)
        {
            _smtc?.UpdateMetadata(metadata.Title, metadata.Artist, metadata.Album);
        }
    }

    private void ClearArtwork()
    {
        ArtworkImage.Source = null;
        ArtworkImage.Visibility = Visibility.Collapsed;
        ArtworkFallback.Visibility = Visibility.Visible;
        _lastArtworkAtUtc = DateTime.MinValue;
        _smtc?.ClearArtwork();
    }

    private void ApplyArtwork(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();

            NativeLog.Write($"artwork {bytes.Length} bytes, {image.PixelWidth}x{image.PixelHeight}");
            _lastArtworkAtUtc = DateTime.UtcNow;
            ArtworkImage.Source = image;
            ArtworkImage.Visibility = Visibility.Visible;
            ArtworkFallback.Visibility = Visibility.Collapsed;
            if (_isRunning)
            {
                _ = _smtc?.UpdateArtworkAsync(bytes);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"カバーアートの読み込みに失敗しました: {ex.Message}");
        }
    }

    private void ApplyProgress(double position, double duration)
    {
        if (double.IsNaN(position) || double.IsInfinity(position) || position < 0)
        {
            position = 0;
        }

        if (!double.IsNaN(duration) && !double.IsInfinity(duration) && duration > 0)
        {
            _lastProgressDuration = duration;
        }

        var knownDuration = _lastProgressDuration > 0 ? _lastProgressDuration : 0;
        if (knownDuration > 0)
        {
            position = Math.Clamp(position, 0, knownDuration);
            Progress.Value = position / knownDuration * 100.0;
            DurationText.Text = FormatTime(knownDuration);
        }
        else
        {
            Progress.Value = 0;
            DurationText.Text = "0:00";
        }

        PositionText.Text = FormatTime(position);
    }

    private void ApplyRemoteVolume(double db)
    {
        var percent = db <= -100 ? 0 : Math.Clamp((db + 30.0) / 30.0 * 100.0, 0, 100);
        _suppressVolume = true;
        VolumeSlider.Value = Math.Round(percent);
        _suppressVolume = false;
        UpdateVolumeLabel(VolumeSlider.Value);
    }

    private void UpdateTransportPanel()
    {
        if (TransportPanel == null)
        {
            return;
        }

        var available = _isRunning &&
                        _playbackState == PlaybackState.Audio &&
                        _dacp?.IsAvailable == true;
        TransportPanel.Visibility = available ? Visibility.Visible : Visibility.Collapsed;

        var enabled = available && !_transportBusy;
        PreviousButton.IsEnabled = enabled;
        PlayPauseButton.IsEnabled = enabled;
        NextButton.IsEnabled = enabled;

        UpdateSmtcState();
    }

    private void UpdateSmtcState()
    {
        if (_smtc == null)
        {
            return;
        }

        var audio = _isRunning && _playbackState == PlaybackState.Audio;
        _smtc.SetAudioActive(audio, audio && _isPaused);
        _smtc.SetTransportAvailable(audio && _dacp?.IsAvailable == true);
    }

    private void PreviousButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SendTransportCommandAsync(DacpCommand.Previous);
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SendTransportCommandAsync(DacpCommand.PlayPause);
    }

    private void NextButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SendTransportCommandAsync(DacpCommand.Next);
    }

    private async Task SendTransportCommandAsync(DacpCommand command)
    {
        var dacp = _dacp;
        if (dacp == null || !dacp.IsAvailable || _transportBusy)
        {
            return;
        }

        _transportBusy = true;
        UpdateTransportPanel();

        try
        {
            var result = await dacp.SendAsync(command);
            if (!ReferenceEquals(dacp, _dacp))
            {
                return;
            }

            if (result.Success)
            {
                switch (command)
                {
                    case DacpCommand.Play:
                        _isPaused = false;
                        break;
                    case DacpCommand.Pause:
                        _isPaused = true;
                        break;
                    case DacpCommand.PlayPause:
                        _isPaused = !_isPaused;
                        break;
                }
                UpdateSmtcState();

                var label = command switch
                {
                    DacpCommand.Previous => "前の曲",
                    DacpCommand.Play => "再生",
                    DacpCommand.Pause => "一時停止",
                    DacpCommand.PlayPause => "再生 / 一時停止",
                    DacpCommand.Next => "次の曲",
                    _ => "操作",
                };
                AppendLog($"送信元アプリに「{label}」を送信しました");
                SetFooter("送信元アプリに操作を送信しました");
            }
            else
            {
                AppendLog($"送信元アプリを操作できませんでした: {result.Error}");
                SetFooter("送信元アプリを操作できませんでした");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"送信元アプリの操作中にエラーが発生しました: {ex.Message}");
        }
        finally
        {
            _transportBusy = false;
            UpdateTransportPanel();
        }
    }

    private void ApplyPin(string pin)
    {
        PinText.Text = pin;
        PinPanel.Visibility = Visibility.Visible;
        SetStatus("PIN を入力", "AccentBrush");
        SetFooter($"接続先の Apple デバイスに PIN {pin} を入力してください");
    }

    private void ClearPin()
    {
        PinPanel.Visibility = Visibility.Collapsed;
        PinText.Text = "0000";
    }

    private void ApplyVideoSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }
        ModeText.Text = $"モード: ミラーリング {width}×{height}";
        _videoWindow?.SetResolution(width, height);
        SetFooter($"画面をミラーリング中（{width}×{height}）");
    }

    private void ShowRuntimeError(int code, string message)
    {
        AppendLog($"エラー {code}: {message}");
        SetStatus("エラー", "DangerBrush");
        SetFooter(message);
    }

    private void ShowStartError(string message)
    {
        _startPending = false;
        ApplyRunningUi(false);
        SetStatus("起動エラー", "DangerBrush");
        SetFooter(message);
        AppendLog(message);
        MessageBox.Show(this, message, "AirBridge", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void PinModeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        var isPassword = PinModeCombo.SelectedIndex == 2;
        if (PasswordInput == null || PasswordHint == null)
        {
            return;
        }
        PasswordInput.Visibility = isPassword ? Visibility.Visible : Visibility.Collapsed;
        PasswordHint.Visibility = isPassword ? Visibility.Visible : Visibility.Collapsed;
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText == null)
        {
            return;
        }

        UpdateVolumeLabel(e.NewValue);
        if (_suppressVolume || !_isRunning || _engine == null)
        {
            return;
        }

        _engine.SetVolume(SliderToDb(e.NewValue));
    }

    private void UpdateVolumeLabel(double value)
    {
        if (VolumeText != null)
        {
            VolumeText.Text = $"{Math.Round(value):0}%";
        }
    }

    private static double SliderToDb(double value)
    {
        if (value <= 0.5)
        {
            return -144.0;
        }
        return -30.0 + 30.0 * (value / 100.0);
    }

    private void SaveSettings()
    {
        if (ReceiverNameBox == null || AppendHostnameCheckBox == null ||
            PortBox == null || VolumeSlider == null)
        {
            return;
        }

        var name = ReceiverNameBox.Text.Trim();
        if (name.Length == 0)
        {
            name = "AirBridge";
        }

        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port < 1024 || port > 65535)
        {
            port = 7000;
        }

        _settings = new SavedSettings
        {
            ReceiverName = name,
            AppendHostname = AppendHostnameCheckBox.IsChecked == true,
            Port = port,
            AudioDeviceId = (AudioDeviceCombo.SelectedItem as AudioDevice)?.Id,
            HlsEnabled = HlsCheckBox.IsChecked == true,
            PinMode = Math.Clamp(PinModeCombo.SelectedIndex, 0, 2),
            NoHold = NoHoldCheckBox.IsChecked == true,
            AutoStart = AutoStartCheckBox.IsChecked == true,
            Volume = VolumeSlider.Value,
            ThemeId = ThemeManager.Current.Id,
        };
        SettingsStore.Save(_settings);
    }

    private void ClearLogButton_Click(object sender, RoutedEventArgs e)
    {
        _logLines.Clear();
        LogBox.Clear();
    }

    private void AppendNativeLog(int level, string message)
    {
        var prefix = level switch
        {
            0 => "ERR ",
            1 => "WARN",
            2 => "INFO",
            _ => "DBG ",
        };
        AppendLog($"{prefix} {message}");
    }

    private void AppendLog(string message)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        _logLines.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");
        while (_logLines.Count > 300)
        {
            _logLines.Dequeue();
        }

        LogBox.Text = string.Join(Environment.NewLine, _logLines);
        LogBox.ScrollToEnd();
    }

    private void SetStatus(string text, string brushKey)
    {
        StatusText.Text = text;
        _statusBrushKey = brushKey;
        StatusDot.Fill = (Brush)FindResource(brushKey);
    }

    private void SetFooter(string text)
    {
        FooterStatus.Text = text;
    }

    private static string FormatTime(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return "0:00";
        }

        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }

    private void Dispatch(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.BeginInvoke(action);
        }
    }
}

using System.Windows.Threading;
using Windows.Media;
using Windows.Storage.Streams;

namespace AirBridge.App.Services;

/// <summary>
/// Bridges AirBridge to the Windows system media transport controls (SMTC).
/// While AirPlay audio is playing, the track appears in the media overlay and
/// the keyboard / headset media keys are forwarded to the sender via DACP.
/// </summary>
public sealed class SmtcService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly SystemMediaTransportControls _controls;
    private readonly SystemMediaTransportControlsDisplayUpdater _updater;
    private readonly SystemMediaTransportControlsTimelineProperties _timeline = new();

    private IRandomAccessStream? _artworkStream;
    private TimeSpan _timelinePosition = TimeSpan.Zero;
    private TimeSpan _timelineDuration = TimeSpan.Zero;
    private string _title = string.Empty;
    private string _artist = string.Empty;
    private string _album = string.Empty;
    private bool _enabled;
    private bool _paused;
    private bool _transportAvailable;
    private bool _disposed;

    public SmtcService(IntPtr windowHandle, Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _controls = SystemMediaTransportControlsInterop.GetForWindow(windowHandle);
        _updater = _controls.DisplayUpdater;
        _updater.AppMediaId = "AirBridge";
        _updater.Type = MediaPlaybackType.Music;

        _controls.IsEnabled = false;
        _controls.IsPlayEnabled = false;
        _controls.IsPauseEnabled = false;
        _controls.IsNextEnabled = false;
        _controls.IsPreviousEnabled = false;
        _controls.ButtonPressed += OnButtonPressed;
    }

    public event Action? PlayRequested;
    public event Action? PauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;

    public void SetAudioActive(bool active, bool paused)
    {
        if (_disposed)
        {
            return;
        }

        if (!active)
        {
            if (_enabled)
            {
                _enabled = false;
                _controls.PlaybackStatus = MediaPlaybackStatus.Stopped;
                _controls.IsEnabled = false;
                ClearMetadata();
            }
            _paused = false;
            return;
        }

        var wasEnabled = _enabled;
        var previousPaused = _paused;
        _paused = paused;
        if (!_enabled)
        {
            _enabled = true;
            _controls.IsEnabled = true;
        }
        _controls.PlaybackStatus = paused
            ? MediaPlaybackStatus.Paused
            : MediaPlaybackStatus.Playing;

        // Re-anchor the system timeline whenever playback starts or resumes so
        // the overlay does not extrapolate from a stale position.
        if (!wasEnabled || previousPaused != paused)
        {
            ApplyTimeline();
        }
    }

    public void SetTransportAvailable(bool available)
    {
        if (_disposed || _transportAvailable == available)
        {
            return;
        }

        _transportAvailable = available;
        _controls.IsPlayEnabled = available;
        _controls.IsPauseEnabled = available;
        _controls.IsNextEnabled = available;
        _controls.IsPreviousEnabled = available;
    }

    public void UpdateMetadata(string? title, string? artist, string? album)
    {
        if (_disposed)
        {
            return;
        }

        title = string.IsNullOrWhiteSpace(title) ? string.Empty : title;
        artist = string.IsNullOrWhiteSpace(artist) ? string.Empty : artist;
        album = string.IsNullOrWhiteSpace(album) ? string.Empty : album;

        if (title == _title && artist == _artist && album == _album)
        {
            return;
        }

        _title = title;
        _artist = artist;
        _album = album;

        var properties = _updater.MusicProperties;
        properties.Title = title;
        properties.Artist = artist;
        properties.AlbumTitle = album;
        _updater.Update();
    }

    public void ClearMetadata()
    {
        if (_disposed)
        {
            return;
        }

        _title = string.Empty;
        _artist = string.Empty;
        _album = string.Empty;

        var properties = _updater.MusicProperties;
        properties.Title = string.Empty;
        properties.Artist = string.Empty;
        properties.AlbumTitle = string.Empty;
        _updater.Thumbnail = null;
        _updater.Update();

        _artworkStream?.Dispose();
        _artworkStream = null;

        _timelinePosition = TimeSpan.Zero;
        _timelineDuration = TimeSpan.Zero;
        ApplyTimeline();
    }

    public void UpdateTimeline(double positionSeconds, double durationSeconds)
    {
        if (_disposed)
        {
            return;
        }

        if (!double.IsFinite(positionSeconds) || positionSeconds < 0)
        {
            positionSeconds = 0;
        }

        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
        {
            durationSeconds = 0;
            positionSeconds = 0;
        }
        else if (positionSeconds > durationSeconds)
        {
            positionSeconds = durationSeconds;
        }

        _timelinePosition = TimeSpan.FromSeconds(positionSeconds);
        _timelineDuration = TimeSpan.FromSeconds(durationSeconds);
        ApplyTimeline();
    }

    private void ApplyTimeline()
    {
        if (_disposed || !_enabled)
        {
            return;
        }

        _timeline.StartTime = TimeSpan.Zero;
        _timeline.MinSeekTime = TimeSpan.Zero;
        _timeline.Position = _timelinePosition;
        _timeline.EndTime = _timelineDuration;
        _timeline.MaxSeekTime = _timelineDuration;

        try
        {
            _controls.UpdateTimelineProperties(_timeline);
        }
        catch
        {
            // Timeline information is optional; never interrupt playback.
        }
    }

    public void ClearArtwork()
    {
        if (_disposed || _artworkStream == null)
        {
            return;
        }

        _updater.Thumbnail = null;
        _updater.Update();
        _artworkStream.Dispose();
        _artworkStream = null;
    }

    public async Task UpdateArtworkAsync(byte[] bytes)
    {
        if (_disposed || bytes.Length == 0)
        {
            return;
        }

        try
        {
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);
            var reference = RandomAccessStreamReference.CreateFromStream(stream);
            if (_disposed)
            {
                stream.Dispose();
                return;
            }

            _updater.Thumbnail = reference;
            _updater.Update();

            var previous = _artworkStream;
            _artworkStream = stream;
            previous?.Dispose();
        }
        catch
        {
            // A thumbnail must never interrupt playback.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _controls.ButtonPressed -= OnButtonPressed;
            _controls.IsEnabled = false;
            _updater.ClearAll();
        }
        catch
        {
        }

        _artworkStream?.Dispose();
        _artworkStream = null;
    }

    private void OnButtonPressed(
        SystemMediaTransportControls sender,
        SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        if (_disposed || !_enabled)
        {
            return;
        }

        Action? action = args.Button switch
        {
            SystemMediaTransportControlsButton.Play => PlayRequested,
            SystemMediaTransportControlsButton.Pause => PauseRequested,
            SystemMediaTransportControlsButton.Next when _transportAvailable => NextRequested,
            SystemMediaTransportControlsButton.Previous when _transportAvailable => PreviousRequested,
            _ => null,
        };

        if (action == null)
        {
            return;
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed && _enabled)
                {
                    action();
                }
            });
        }
        catch (InvalidOperationException)
        {
            // The window is closing; nothing to forward.
        }
    }
}

using System.Net.Http;

namespace AirBridge.Core.Dacp;

/// <summary>
/// Discovers the sender's DACP service and sends transport commands to it.
/// The DACP tokens are session-scoped; call <see cref="SetTokens"/> with null
/// values when the AirPlay session ends.
/// </summary>
public sealed class DacpController : IDisposable
{
    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private CancellationTokenSource? _discoveryCts;
    private string? _dacpId;
    private string? _activeRemote;
    private DacpEndpoint? _endpoint;
    private long _generation;
    private bool _disposed;

    /// <summary>Raised when transport commands become available or unavailable.</summary>
    public event Action<bool>? AvailabilityChanged;

    public DacpController(Action<string>? log = null)
    {
        _log = log;

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(4),
        };
    }

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return _endpoint != null && !string.IsNullOrEmpty(_activeRemote);
            }
        }
    }

    public void SetTokens(string? dacpId, string? activeRemote)
    {
        dacpId = string.IsNullOrWhiteSpace(dacpId) ? null : dacpId.Trim();
        activeRemote = string.IsNullOrWhiteSpace(activeRemote) ? null : activeRemote.Trim();

        CancellationTokenSource? previous;
        long generation;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_dacpId == dacpId &&
                _activeRemote == activeRemote &&
                (_endpoint != null || _discoveryCts != null))
            {
                return;
            }

            previous = _discoveryCts;
            _discoveryCts = null;
            _dacpId = dacpId;
            _activeRemote = activeRemote;
            _endpoint = null;
            generation = ++_generation;
        }

        previous?.Cancel();
        previous?.Dispose();

        AvailabilityChanged?.Invoke(false);

        if (dacpId == null || activeRemote == null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            if (_disposed || generation != _generation)
            {
                cts.Dispose();
                return;
            }
            _discoveryCts = cts;
        }

        _ = Task.Run(() => Discover(dacpId, generation, cts));
    }

    public async Task<DacpSendResult> SendAsync(
        DacpCommand command,
        CancellationToken cancellationToken = default)
    {
        DacpEndpoint? endpoint;
        string? activeRemote;
        lock (_gate)
        {
            if (_disposed)
            {
                return new DacpSendResult(false, 0, "DACP コントローラーは終了しています。");
            }
            endpoint = _endpoint;
            activeRemote = _activeRemote;
        }

        if (endpoint == null || string.IsNullOrEmpty(activeRemote))
        {
            return new DacpSendResult(false, 0, "送信元の DACP サービスがまだ見つかっていません。");
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                endpoint.BuildCommandUri(command));
            request.Headers.TryAddWithoutValidation("Active-Remote", activeRemote);
            request.Headers.ConnectionClose = true;

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return new DacpSendResult(true, status, null);
            }

            var error = $"HTTP {status} {response.ReasonPhrase}".TrimEnd();
            _log?.Invoke($"DACP: {command.ToPath()} が拒否されました ({error})");
            return new DacpSendResult(false, status, error);
        }
        catch (OperationCanceledException)
        {
            return new DacpSendResult(false, 0, "送信がタイムアウトしました。");
        }
        catch (HttpRequestException ex)
        {
            _log?.Invoke($"DACP: {command.ToPath()} の送信に失敗しました: {ex.Message}");
            return new DacpSendResult(false, 0, ex.Message);
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _generation++;
            cts = _discoveryCts;
            _discoveryCts = null;
            _endpoint = null;
            _dacpId = null;
            _activeRemote = null;
        }

        cts?.Cancel();
        cts?.Dispose();
        _http.Dispose();
    }

    private void Discover(
        string dacpId,
        long generation,
        CancellationTokenSource cts)
    {
        try
        {
            var endpoint = DacpMdns.Resolve(dacpId, DiscoveryTimeout, _log, cts.Token);

            lock (_gate)
            {
                if (_disposed || generation != _generation || _discoveryCts != cts)
                {
                    return;
                }
                _endpoint = endpoint;
            }

            if (endpoint != null)
            {
                _log?.Invoke($"DACP: 送信元の制御サービスを検出しました ({endpoint.Host}:{endpoint.Port})");
            }
            else
            {
                _log?.Invoke("DACP: 送信元の制御サービスを検出できませんでした");
            }

            lock (_gate)
            {
                if (_disposed || generation != _generation || _discoveryCts != cts)
                {
                    return;
                }
            }
            AvailabilityChanged?.Invoke(endpoint != null);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_disposed || generation != _generation || _discoveryCts != cts)
                {
                    return;
                }
            }

            _log?.Invoke($"DACP: 探索中にエラーが発生しました: {ex.Message}");
            AvailabilityChanged?.Invoke(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_discoveryCts == cts)
                {
                    _discoveryCts = null;
                }
            }
            cts.Dispose();
        }
    }
}

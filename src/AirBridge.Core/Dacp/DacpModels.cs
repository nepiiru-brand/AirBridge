using System.Net;

namespace AirBridge.Core.Dacp;

public enum DacpCommand
{
    Previous,
    Play,
    Pause,
    PlayPause,
    Next,
}

public static class DacpCommandExtensions
{
    public static string ToPath(this DacpCommand command) => command switch
    {
        DacpCommand.Previous => "previtem",
        DacpCommand.Play => "play",
        DacpCommand.Pause => "pause",
        DacpCommand.PlayPause => "playpause",
        DacpCommand.Next => "nextitem",
        _ => throw new ArgumentOutOfRangeException(nameof(command)),
    };
}

public sealed record DacpEndpoint(string HostName, IPAddress? Address, int Port)
{
    public string Host => Address?.ToString() ?? HostName;

    public Uri BuildCommandUri(DacpCommand command)
    {
        var host = Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]" : Host;
        return new Uri($"http://{host}:{Port}/ctrl-int/1/{command.ToPath()}");
    }
}

public readonly record struct DacpSendResult(bool Success, int StatusCode, string? Error);

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Media.Control;

namespace Partner.Desktop.Input;

public enum MediaAction { Play, Pause, NextTrack }

internal sealed record MediaApplication(string? AppId, string? Executable, bool AllowExecutableName)
{
    public string? CacheIdentity => AppId ?? Executable;

    public bool Matches(string source) => string.Equals(source, AppId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(source, Executable, StringComparison.OrdinalIgnoreCase)
        || (AllowExecutableName && Executable is not null
            && string.Equals(source, Path.GetFileName(Executable), StringComparison.OrdinalIgnoreCase));

    public static MediaApplication? Of(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            var length = 0u;
            string? appId = null;
            const int insufficientBuffer = 122;
            var processHandle = process.Handle;
            if (GetApplicationUserModelId(processHandle, ref length, null) == insufficientBuffer && length <= 1024)
            {
                var value = new StringBuilder((int)length);
                if (GetApplicationUserModelId(processHandle, ref length, value) == 0) appId = value.ToString();
            }

            string? executable = null;
            try { executable = process.MainModule?.FileName; }
            catch (Win32Exception) { }
            if (appId is null && executable is null) return null;

            // Some unpackaged players publish only an executable name. Use it only when it uniquely
            // identifies a running process.
            var allowName = false;
            if (appId is null && executable is not null)
            {
                var instances = Process.GetProcessesByName(process.ProcessName);
                try { allowName = instances.Length == 1 && instances[0].Id == processId; }
                finally { foreach (var instance in instances) instance.Dispose(); }
            }
            else allowName = false;
            return new(appId, executable, allowName);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(nint process, ref uint length, StringBuilder? appId);
}

internal enum PlaybackState { Unknown, Paused, Playing }

internal sealed record MediaTrack(string Title, string Artist, string Album, uint Number);

internal sealed record MediaState(PlaybackState Playback, MediaTrack? Track)
{
    public bool Satisfies(MediaAction action) => action switch
    {
        MediaAction.Play => Playback == PlaybackState.Playing,
        MediaAction.Pause => Playback == PlaybackState.Paused,
        _ => false,
    };

    public bool Confirms(MediaAction action, MediaState before) => action == MediaAction.NextTrack
        ? Track is not null && before.Track is not null && Track != before.Track
        : Satisfies(action) && !before.Satisfies(action);
}

internal interface IMediaSession
{
    Task<MediaState> ReadAsync(MediaAction action, CancellationToken ct);
    bool Supports(MediaAction action);
    Task<bool> SendAsync(MediaAction action, CancellationToken ct);
}

internal sealed record MediaSessionLookup(IMediaSession? Session, bool Ambiguous = false);

internal static class MediaSessions
{
    public static async Task<MediaSessionLookup> FindAsync(MediaApplication app, CancellationToken ct)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct).ConfigureAwait(false);
        var matches = manager.GetSessions().Where(session => app.Matches(session.SourceAppUserModelId)).Take(2).ToArray();
        return matches.Length switch
        {
            0 => new(null),
            1 => new(new SmtcSession(matches[0])),
            _ => new(null, Ambiguous: true),
        };
    }

    private sealed class SmtcSession(GlobalSystemMediaTransportControlsSession session) : IMediaSession
    {
        public bool Supports(MediaAction action)
        {
            var controls = session.GetPlaybackInfo()?.Controls;
            return action switch
            {
                MediaAction.Play => controls?.IsPlayEnabled == true,
                MediaAction.Pause => controls?.IsPauseEnabled == true,
                MediaAction.NextTrack => controls?.IsNextEnabled == true,
                _ => false,
            };
        }

        public async Task<MediaState> ReadAsync(MediaAction action, CancellationToken ct)
        {
            var playback = session.GetPlaybackInfo()?.PlaybackStatus switch
            {
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => PlaybackState.Playing,
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => PlaybackState.Paused,
                _ => PlaybackState.Unknown,
            };
            MediaTrack? track = null;
            if (action == MediaAction.NextTrack)
            {
                var metadata = await session.TryGetMediaPropertiesAsync().AsTask(ct).ConfigureAwait(false);
                if (metadata is not null && (!string.IsNullOrEmpty(metadata.Title) || metadata.TrackNumber != 0))
                    track = new(metadata.Title, metadata.Artist, metadata.AlbumTitle, (uint)metadata.TrackNumber);
            }
            return new(playback, track);
        }

        public Task<bool> SendAsync(MediaAction action, CancellationToken ct) => (action switch
        {
            MediaAction.Play => session.TryPlayAsync(),
            MediaAction.Pause => session.TryPauseAsync(),
            MediaAction.NextTrack => session.TrySkipNextAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        }).AsTask(ct);
    }
}

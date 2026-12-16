using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using MediaBrowser.Model.Entities;

namespace MediaBrowser.Controller.MediaEncoding;

/// <summary>
/// Looks up pre-transcoded Dolby Digital Plus with Atmos (E-AC-3 JOC) sidecar .mka tracks served by the
/// local <c>ddp-atmos-proxy</c> sidecar (<c>JELLYFIN_DDP_ATMOS_URL</c>, e.g. <c>http://127.0.0.1:8098</c>).
/// Only consulted inside <see cref="SingleAudioTrack"/> (Google TV Streamer), so Ugoos and Web are untouched.
/// </summary>
public static class DdpAtmosSidecar
{
    private const string DefaultMediaRoot = "/media/movies";
    private static readonly object _lock = new();
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private static string? _loadedBaseUrl;
    private static DateTime _lastCheck;
    private static bool _lastLoadSucceeded;
    private static Dictionary<string, SidecarEntry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Tries to find the first pre-transcoded DD+ Atmos sidecar track matching the given source media path and audio stream index.
    /// </summary>
    /// <param name="mediaPath">The source media file path as Jellyfin sees it.</param>
    /// <param name="srcStreamIndex">The audio stream index inside the source container.</param>
    /// <returns>The matching sidecar track, or <c>null</c> when disabled or not present in the bucket index.</returns>
    public static TrackMatch? TryGetTrack(string? mediaPath, int srcStreamIndex)
        => TryGetTracks(mediaPath, srcStreamIndex).FirstOrDefault();

    /// <summary>
    /// Returns all pre-transcoded DD+ Atmos sidecar tracks (including optional alternate variants) matching the given
    /// source media path and audio stream index.
    /// </summary>
    /// <param name="mediaPath">The source media file path as Jellyfin sees it.</param>
    /// <param name="srcStreamIndex">The audio stream index inside the source container.</param>
    /// <returns>All matching sidecar tracks in index order, or an empty list.</returns>
    public static IReadOnlyList<TrackMatch> TryGetTracks(string? mediaPath, int srcStreamIndex)
    {
        var entries = TryLoadForPath(mediaPath, out var relPath);
        return entries is null || relPath is null
            ? Array.Empty<TrackMatch>()
            : MatchAll(entries, relPath, srcStreamIndex);
    }

    /// <summary>
    /// Tries to find a pre-transcoded DD+ Atmos sidecar track by its exposed Jellyfin audio stream index
    /// (which equals <see cref="SidecarTrack.SrcStreamIndex"/> for primary tracks or a synthetic <c>stream_index</c> for variants).
    /// </summary>
    /// <param name="mediaPath">The source media file path as Jellyfin sees it.</param>
    /// <param name="streamIndex">The exposed Jellyfin audio stream index.</param>
    /// <returns>The matching sidecar track, or <c>null</c>.</returns>
    public static TrackMatch? TryGetByStreamIndex(string? mediaPath, int streamIndex)
    {
        var entries = TryLoadForPath(mediaPath, out var relPath);
        return entries is null || relPath is null
            ? null
            : MatchByStreamIndex(entries, relPath, streamIndex);
    }

    /// <summary>
    /// Looks up the first matching sidecar track in a parsed index dictionary.
    /// </summary>
    /// <param name="entries">The parsed index entries keyed by relative source path.</param>
    /// <param name="relativePath">The source path relative to the media root.</param>
    /// <param name="srcStreamIndex">The audio stream index inside the source container.</param>
    /// <returns>The matching sidecar track, or <c>null</c>.</returns>
    public static TrackMatch? Match(IReadOnlyDictionary<string, SidecarEntry> entries, string relativePath, int srcStreamIndex)
        => MatchAll(entries, relativePath, srcStreamIndex).FirstOrDefault();

    /// <summary>
    /// Looks up all matching sidecar tracks for a source stream in a parsed index dictionary.
    /// </summary>
    /// <param name="entries">The parsed index entries keyed by relative source path.</param>
    /// <param name="relativePath">The source path relative to the media root.</param>
    /// <param name="srcStreamIndex">The audio stream index inside the source container.</param>
    /// <returns>All matching sidecar tracks in index order.</returns>
    public static IReadOnlyList<TrackMatch> MatchAll(IReadOnlyDictionary<string, SidecarEntry> entries, string relativePath, int srcStreamIndex)
    {
        if (!entries.TryGetValue(relativePath, out var entry))
        {
            return Array.Empty<TrackMatch>();
        }

        List<TrackMatch>? matches = null;
        foreach (var tr in entry.Tracks)
        {
            if (tr.SrcStreamIndex == srcStreamIndex)
            {
                matches ??= new List<TrackMatch>();
                matches.Add(ToMatch(entry, tr));
            }
        }

        return matches is null ? Array.Empty<TrackMatch>() : matches;
    }

    /// <summary>
    /// Looks up a sidecar track by its exposed Jellyfin audio stream index in a parsed index dictionary.
    /// </summary>
    /// <param name="entries">The parsed index entries keyed by relative source path.</param>
    /// <param name="relativePath">The source path relative to the media root.</param>
    /// <param name="streamIndex">The exposed Jellyfin audio stream index.</param>
    /// <returns>The matching sidecar track, or <c>null</c>.</returns>
    public static TrackMatch? MatchByStreamIndex(IReadOnlyDictionary<string, SidecarEntry> entries, string relativePath, int streamIndex)
    {
        if (!entries.TryGetValue(relativePath, out var entry))
        {
            return null;
        }

        foreach (var tr in entry.Tracks)
        {
            if (tr.EffectiveStreamIndex == streamIndex)
            {
                return ToMatch(entry, tr);
            }
        }

        return null;
    }

    private static TrackMatch ToMatch(SidecarEntry entry, SidecarTrack tr)
        => new(entry.MkaKey, tr.MkaTrackIndex, entry.BitrateKbps, tr.Language, tr.DelayMs, tr.SrcStreamIndex, tr.EffectiveStreamIndex, tr.Title);

    private static Dictionary<string, SidecarEntry>? TryLoadForPath(string? mediaPath, out string? relPath)
    {
        relPath = null;
        var baseUrl = NormalizeBaseUrl(Environment.GetEnvironmentVariable("JELLYFIN_DDP_ATMOS_URL"));
        if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(mediaPath))
        {
            return null;
        }

        relPath = ToRelativePath(mediaPath, Environment.GetEnvironmentVariable("JELLYFIN_DDP_ATMOS_MEDIA_ROOT"));
        if (string.IsNullOrEmpty(relPath))
        {
            return null;
        }

        return Load(baseUrl);
    }

    /// <summary>
    /// Converts a Jellyfin media path (e.g. <c>/media/movies/kids/...</c>) to a bucket index relative key (<c>kids/...</c>).
    /// </summary>
    /// <param name="mediaPath">The full media path.</param>
    /// <param name="mediaRoot">Optional media root override (defaults to <c>/media/movies</c>).</param>
    /// <returns>The relative path with forward slashes, or <c>null</c> if outside the root.</returns>
    public static string? ToRelativePath(string? mediaPath, string? mediaRoot = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return null;
        }

        var root = string.IsNullOrWhiteSpace(mediaRoot) ? DefaultMediaRoot : mediaRoot.Trim();
        root = root.Replace('\\', '/').TrimEnd('/');
        var norm = mediaPath.Replace('\\', '/');
        var prefix = root + "/";
        if (!norm.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        return norm[prefix.Length..];
    }

    /// <summary>
    /// Parses the <c>_index.json</c> document returned by <c>ddp-atmos-proxy</c>.
    /// </summary>
    /// <param name="json">The raw JSON text.</param>
    /// <returns>Entries keyed by relative source path.</returns>
    public static Dictionary<string, SidecarEntry> ParseIndex(string json)
    {
        var result = new Dictionary<string, SidecarEntry>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var prop in entries.EnumerateObject())
        {
            var val = prop.Value;
            if (!val.TryGetProperty("mka_key", out var keyProp) || keyProp.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var mkaKey = keyProp.GetString();
            if (string.IsNullOrEmpty(mkaKey))
            {
                continue;
            }

            var bitrateKbps = val.TryGetProperty("bitrate_kbps", out var brProp) && brProp.TryGetInt32(out var br) && br > 0
                ? br
                : 1024;

            var tracks = new List<SidecarTrack>();
            if (val.TryGetProperty("tracks", out var tracksProp) && tracksProp.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var t in tracksProp.EnumerateArray())
                {
                    if (!t.TryGetProperty("src_stream_index", out var srcProp) || !srcProp.TryGetInt32(out var srcIdx))
                    {
                        idx++;
                        continue;
                    }

                    var mkaTrackIdx = t.TryGetProperty("mka_track_index", out var mkaProp) && mkaProp.TryGetInt32(out var mi)
                        ? mi
                        : idx;
                    var lang = t.TryGetProperty("language", out var langProp) && langProp.ValueKind == JsonValueKind.String
                        ? langProp.GetString()
                        : null;
                    var delayMs = t.TryGetProperty("delay_ms", out var dProp) && dProp.TryGetInt32(out var d)
                        ? d
                        : 0;
                    int? streamIdx = t.TryGetProperty("stream_index", out var siProp) && siProp.TryGetInt32(out var si)
                        ? si
                        : null;
                    var rawTitle = t.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String
                        ? titleProp.GetString()?.Trim()
                        : null;
                    var title = string.IsNullOrEmpty(rawTitle) ? null : rawTitle;

                    tracks.Add(new SidecarTrack(srcIdx, mkaTrackIdx, lang, delayMs, streamIdx, title));
                    idx++;
                }
            }

            if (tracks.Count > 0)
            {
                result[prop.Name] = new SidecarEntry(mkaKey, bitrateKbps, tracks);
            }
        }

        return result;
    }

    /// <summary>
    /// Builds the local proxy URL for an <c>.mka</c> key.
    /// </summary>
    /// <param name="baseUrl">The proxy base URL, e.g. <c>http://127.0.0.1:8098</c>.</param>
    /// <param name="mkaKey">The RGW object key.</param>
    /// <param name="withEdl">Whether to request on-the-fly 32 ms silent DD+ Atmos EDL frame muting.</param>
    /// <returns>The encoded proxy URL.</returns>
    public static string BuildUrl(string baseUrl, string mkaKey, bool withEdl)
    {
        var encoded = string.Join('/', mkaKey.Split('/').Select(Uri.EscapeDataString));
        var url = $"{baseUrl.TrimEnd('/')}/mka/{encoded}";
        return withEdl ? url + "?edl=1" : url;
    }

    /// <summary>
    /// Clones an offered audio <see cref="MediaStream"/> for API DTO responses so clients see DD+ Atmos metadata
    /// without exposing internal proxy URLs or marking the stream as client-fetched external.
    /// </summary>
    /// <param name="original">The original internal audio stream.</param>
    /// <param name="match">The matched DD+ Atmos sidecar track.</param>
    /// <returns>A cloned <see cref="MediaStream"/> describing the DD+ Atmos output.</returns>
    public static MediaStream CloneForDto(MediaStream original, TrackMatch match)
        => CloneBase(original, match, isExternal: false, externalPath: null);

    /// <summary>
    /// Builds the local proxy URL for an <c>.mka</c> key using <c>JELLYFIN_DDP_ATMOS_URL</c>.
    /// </summary>
    /// <param name="mkaKey">The RGW object key.</param>
    /// <param name="withEdl">Whether to enable 32 ms silent DD+ Atmos EDL muting in the proxy.</param>
    /// <returns>The encoded proxy URL.</returns>
    public static string BuildProxyUrl(string mkaKey, bool withEdl)
    {
        var baseUrl = NormalizeBaseUrl(Environment.GetEnvironmentVariable("JELLYFIN_DDP_ATMOS_URL"))!;
        return BuildUrl(baseUrl, mkaKey, withEdl);
    }

    /// <summary>
    /// Clones an offered audio <see cref="MediaStream"/> for FFmpeg HLS execution while keeping
    /// <see cref="MediaStream.Path"/> null (matching internal streams so <see cref="EncodingHelper.FindIndex"/>
    /// never shifts subsequent internal subtitle stream indexes).
    /// </summary>
    /// <param name="original">The original internal audio stream.</param>
    /// <param name="match">The matched DD+ Atmos sidecar track.</param>
    /// <returns>A cloned <see cref="MediaStream"/> describing the DD+ Atmos stream for codec copy negotiation.</returns>
    public static MediaStream CloneForStreaming(MediaStream original, TrackMatch match)
        => CloneBase(original, match, isExternal: false, externalPath: null);

    private static MediaStream CloneBase(MediaStream original, TrackMatch match, bool isExternal, string? externalPath)
    {
        var index = match.StreamIndex ?? original.Index;
        return new MediaStream
        {
            Type = MediaStreamType.Audio,
            Index = index,
            Codec = "eac3",
            Profile = "Dolby Digital Plus + Dolby Atmos",
            Channels = 6,
            ChannelLayout = "5.1",
            SampleRate = 48000,
            BitRate = match.BitrateKbps * 1000,
            Language = !string.IsNullOrEmpty(original.Language) ? original.Language : match.Language,
            Title = !string.IsNullOrEmpty(match.Title) ? match.Title : null,
            IsDefault = index == original.Index && original.IsDefault,
            IsForced = original.IsForced,
            IsHearingImpaired = original.IsHearingImpaired,
            LocalizedDefault = original.LocalizedDefault,
            LocalizedExternal = original.LocalizedExternal,
            LocalizedHearingImpaired = original.LocalizedHearingImpaired,
            IsExternal = isExternal,
            Path = externalPath
        };
    }

    private static string? NormalizeBaseUrl(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimEnd('/');

    private static Dictionary<string, SidecarEntry> Load(string baseUrl)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var ttl = _lastLoadSucceeded ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(10);
            if (baseUrl == _loadedBaseUrl && now - _lastCheck < ttl)
            {
                return _entries;
            }

            _lastCheck = now;
            try
            {
                using var response = _http.GetAsync($"{baseUrl}/_index.json").GetAwaiter().GetResult();
                response.EnsureSuccessStatusCode();
                var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                _entries = ParseIndex(json);
                _loadedBaseUrl = baseUrl;
                _lastLoadSucceeded = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                // Keep the last good index (or empty) so playback gracefully falls back to normal DD+ 5.1.
                _loadedBaseUrl = baseUrl;
                _lastLoadSucceeded = false;
            }

            return _entries;
        }
    }

    /// <summary>
    /// One entry in <c>_index.json</c>.
    /// </summary>
    /// <param name="MkaKey">RGW object key for the <c>.mka</c> file.</param>
    /// <param name="BitrateKbps">Audio bitrate in kbps (1024).</param>
    /// <param name="Tracks">Tracks inside the <c>.mka</c>.</param>
    public sealed record SidecarEntry(string MkaKey, int BitrateKbps, IReadOnlyList<SidecarTrack> Tracks);

    /// <summary>
    /// One audio track entry inside a sidecar <c>.mka</c>.
    /// </summary>
    /// <param name="SrcStreamIndex">Matching stream index in the source MKV.</param>
    /// <param name="MkaTrackIndex">0-based audio stream index inside the <c>.mka</c>.</param>
    /// <param name="Language">ISO 639-2 language code.</param>
    /// <param name="DelayMs">Preserved A/V sync delay in milliseconds.</param>
    /// <param name="StreamIndex">Optional exposed Jellyfin stream index for alternate variants; defaults to <paramref name="SrcStreamIndex"/>.</param>
    /// <param name="Title">Optional display title prefix for distinguishing alternate variants.</param>
    public sealed record SidecarTrack(
        int SrcStreamIndex,
        int MkaTrackIndex,
        string? Language,
        int DelayMs,
        int? StreamIndex = null,
        string? Title = null)
    {
        /// <summary>
        /// Gets the exposed Jellyfin audio stream index for this track.
        /// </summary>
        public int EffectiveStreamIndex => StreamIndex ?? SrcStreamIndex;
    }

    /// <summary>
    /// Resolved sidecar track for a specific source stream.
    /// </summary>
    /// <param name="MkaKey">RGW object key for the <c>.mka</c> file.</param>
    /// <param name="MkaTrackIndex">0-based audio stream index inside the <c>.mka</c>.</param>
    /// <param name="BitrateKbps">Audio bitrate in kbps.</param>
    /// <param name="Language">ISO 639-2 language code.</param>
    /// <param name="DelayMs">Preserved A/V sync delay in milliseconds.</param>
    /// <param name="SrcStreamIndex">Optional matching stream index in the source MKV.</param>
    /// <param name="StreamIndex">Optional exposed Jellyfin audio stream index.</param>
    /// <param name="Title">Optional display title prefix.</param>
    public sealed record TrackMatch(
        string MkaKey,
        int MkaTrackIndex,
        int BitrateKbps,
        string? Language,
        int DelayMs,
        int? SrcStreamIndex = null,
        int? StreamIndex = null,
        string? Title = null);
}

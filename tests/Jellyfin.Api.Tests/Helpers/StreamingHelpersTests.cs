using System.Collections.Generic;
using System.IO;
using Jellyfin.Api.Helpers;
using Jellyfin.Api.Models.StreamingDtos;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Api.Tests.Helpers;

public class StreamingHelpersTests
{
    private static IServerConfigurationManager CreateConfigManager()
    {
        var transcodePath = Path.Combine(Path.GetTempPath(), "jellyfin-streaming-helpers-test");
        Directory.CreateDirectory(transcodePath);

        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.CachePath).Returns(Path.GetTempPath());

        var config = new Mock<IServerConfigurationManager>();
        config.Setup(c => c.CommonApplicationPaths).Returns(appPaths.Object);
        config.Setup(c => c.GetConfiguration("encoding")).Returns(new EncodingOptions
        {
            TranscodingTempPath = transcodePath
        });
        return config.Object;
    }

    private static StreamState CreateVideoState(
        string outputVideoCodec,
        string? videoProfile,
        int? videoBitrate = 71444815,
        int? maxWidth = 3840,
        int? maxHeight = 2160,
        string outputAudioCodec = "aac",
        Dictionary<string, string?>? extraStreamOptions = null)
    {
        var streamOptions = new Dictionary<string, string?>();
        if (videoProfile is not null)
        {
            var codecKey = string.Equals(outputVideoCodec, "copy", System.StringComparison.OrdinalIgnoreCase)
                ? "hevc-profile"
                : outputVideoCodec + "-profile";
            streamOptions[codecKey] = videoProfile;
        }

        if (extraStreamOptions is not null)
        {
            foreach (var kvp in extraStreamOptions)
            {
                streamOptions[kvp.Key] = kvp.Value;
            }
        }

        var request = new HlsVideoRequestDto
        {
            DeviceId = "chrome-device",
            PlaySessionId = "session-1",
            AudioStreamIndex = 1,
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            StreamOptions = streamOptions
        };

        return new StreamState(
            new Mock<IMediaSourceManager>().Object,
            TranscodingJobType.Hls,
            new Mock<ITranscodeManager>().Object)
        {
            Request = request,
            MediaSource = new MediaSourceInfo(),
            MediaPath = "/media/movies/dad/Fury (2014)/Fury (2014).mkv",
            UserAgent = "Mozilla/5.0 Chrome/152.0.0.0",
            VideoStream = new MediaStream
            {
                Type = MediaStreamType.Video,
                Codec = "hevc",
                BitRate = 71444815,
                Width = 3840,
                Height = 2160
            },
            OutputVideoCodec = outputVideoCodec,
            OutputVideoBitrate = videoBitrate,
            OutputAudioCodec = outputAudioCodec
        };
    }

    [Fact]
    public void GetOutputFilePath_SameVariantDifferentSegmentOptions_Matches()
    {
        var config = CreateConfigManager();
        using var initSeg = CreateVideoState("copy", "main10", extraStreamOptions: new Dictionary<string, string?>
        {
            ["runtimeTicks"] = "0",
            ["actualSegmentLengthTicks"] = "0"
        });
        using var mediaSeg = CreateVideoState("copy", "main10", extraStreamOptions: new Dictionary<string, string?>
        {
            ["runtimeTicks"] = "17026590000",
            ["actualSegmentLengthTicks"] = "17520000"
        });

        var p1 = StreamingHelpers.GetOutputFilePath(initSeg, ".mp4", config, "chrome-device", "session-1");
        var p2 = StreamingHelpers.GetOutputFilePath(mediaSeg, ".mp4", config, "chrome-device", "session-1");

        Assert.Equal(p1, p2);
    }

    [Fact]
    public void GetOutputFilePath_HevcCopyVsH264FallbackSameSession_Differs()
    {
        var config = CreateConfigManager();
        using var hevcCopy = CreateVideoState("copy", "main10");
        using var h264Fallback = CreateVideoState("h264", null);

        var p1 = StreamingHelpers.GetOutputFilePath(hevcCopy, ".mp4", config, "chrome-device", "session-1");
        var p2 = StreamingHelpers.GetOutputFilePath(h264Fallback, ".mp4", config, "chrome-device", "session-1");

        Assert.NotEqual(p1, p2);
    }

    [Fact]
    public void GetOutputFilePath_HevcHdr10VsHevcSdrFallbackSameSession_Differs()
    {
        var config = CreateConfigManager();
        using var hevcHdr10 = CreateVideoState("hevc", "main10");
        using var hevcSdr = CreateVideoState("hevc", "main");

        var p1 = StreamingHelpers.GetOutputFilePath(hevcHdr10, ".mp4", config, "chrome-device", "session-1");
        var p2 = StreamingHelpers.GetOutputFilePath(hevcSdr, ".mp4", config, "chrome-device", "session-1");

        Assert.NotEqual(p1, p2);
    }

    [Fact]
    public void GetOutputFilePath_DifferentAbrBitratesSameSession_Differs()
    {
        var config = CreateConfigManager();
        using var high = CreateVideoState("hevc", "main10", videoBitrate: 40000000);
        using var low = CreateVideoState("hevc", "main10", videoBitrate: 20000000);

        var p1 = StreamingHelpers.GetOutputFilePath(high, ".mp4", config, "chrome-device", "session-1");
        var p2 = StreamingHelpers.GetOutputFilePath(low, ".mp4", config, "chrome-device", "session-1");

        Assert.NotEqual(p1, p2);
    }

    [Fact]
    public void ApplySingleAudioAndDdpAtmos_ReusedMediaSourceWithSecondary71Eac3_PreservesAtmosAcrossSegments()
    {
        const string MediaPath = "/media/movies/kids/Toy Story 4 (2019) [tmdbid-301528]/Toy Story 4 (2019) [tmdbid-301528].mkv";
        const string MkaKey = "kids/Toy Story 4 (2019) [tmdbid-301528]/Toy Story 4 (2019) [tmdbid-301528].mka";

        // Matches Toy Story 4's layout: TrueHD 7.1 Atmos (stream 1), AC-3 5.1 (stream 2), E-AC-3 7.1 (stream 3).
        var sharedMediaSource = new MediaSourceInfo
        {
            Path = MediaPath,
            MediaStreams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video, Index = 0, Codec = "hevc" },
                new() { Type = MediaStreamType.Audio, Index = 1, Codec = "truehd", Profile = "Dolby TrueHD + Dolby Atmos", Channels = 8, Language = "eng", IsDefault = true },
                new() { Type = MediaStreamType.Audio, Index = 2, Codec = "ac3", Channels = 6, BitRate = 640000, Language = "eng" },
                new() { Type = MediaStreamType.Audio, Index = 3, Codec = "eac3", Channels = 8, BitRate = 1024000, Language = "eng" }
            }
        };

        var match = new DdpAtmosSidecar.TrackMatch(MkaKey, 0, 1024, "eng", 0, SrcStreamIndex: 1, StreamIndex: 1);
        DdpAtmosSidecar.TrackMatch? ByStream(string? p, int idx) => p == MediaPath && idx == 1 ? match : null;
        DdpAtmosSidecar.TrackMatch? ByTrack(string? p, int idx) => p == MediaPath && idx == 1 ? match : null;
        static string BuildUrl(string key, bool edl) => DdpAtmosSidecar.BuildUrl("http://127.0.0.1:8098", key, edl);

        // Simulate segment 0.ts followed by segment 1.ts reusing currentJob.MediaSource.
        for (var seg = 0; seg < 2; seg++)
        {
            var req = new HlsVideoRequestDto
            {
                DeviceId = "gtv-streamer",
                PlaySessionId = "session-ts4",
                AudioStreamIndex = 1,
                AudioCodec = "copy"
            };
            using var state = new StreamState(
                new Mock<IMediaSourceManager>().Object,
                TranscodingJobType.Hls,
                new Mock<ITranscodeManager>().Object)
            {
                Request = req,
                MediaSource = sharedMediaSource,
                IsInputVideo = true
            };

            var (singleAudio, ddpOverride) = StreamingHelpers.ApplySingleAudioAndDdpAtmos(
                state, req, sharedMediaSource, ByStream, ByTrack, BuildUrl, () => true);

            Assert.True(singleAudio);
            Assert.NotNull(ddpOverride);
            Assert.Equal(1, req.AudioStreamIndex);
            Assert.Equal("eac3", ddpOverride!.Codec);
            Assert.Equal("Dolby Digital Plus + Dolby Atmos", ddpOverride.Profile);
            Assert.Equal(6, ddpOverride.Channels);
            Assert.Equal(0, state.ExternalAudioStreamIndex);
            Assert.True(state.ExternalAudioHandlesEdlMute);
            Assert.EndsWith("?edl=1", state.ExternalAudioPath, System.StringComparison.Ordinal);

            // Cached MediaSource.MediaStreams must remain unmutated so subsequent segments rank stream 1 as TrueHD 7.1.
            Assert.Equal("truehd", sharedMediaSource.MediaStreams[1].Codec);
            Assert.Equal(8, sharedMediaSource.MediaStreams[1].Channels);
        }
    }

    [Fact]
    public void ApplySingleAudioAndDdpAtmos_ReusedMediaSourceWithSyntheticVariantIndex_PreservesVariantAcrossSegments()
    {
        const string MediaPath = "/media/movies/parents/Ready Player One (2018) [tmdbid-333339]/Ready Player One (2018) [tmdbid-333339].mkv";
        const string MkaKey = "parents/Ready Player One (2018) [tmdbid-333339]/Ready Player One (2018) [tmdbid-333339].mka";

        var sharedMediaSource = new MediaSourceInfo
        {
            Path = MediaPath,
            MediaStreams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video, Index = 0, Codec = "hevc" },
                new() { Type = MediaStreamType.Audio, Index = 1, Codec = "truehd", Profile = "Dolby TrueHD + Dolby Atmos", Channels = 8, Language = "eng", IsDefault = true },
                new() { Type = MediaStreamType.Audio, Index = 3, Codec = "dts", Profile = "DTS-HD MA", Channels = 6, Language = "eng" }
            }
        };

        var variant = new DdpAtmosSidecar.TrackMatch(MkaKey, 1, 1024, "eng", 0, SrcStreamIndex: 1, StreamIndex: 1001, Title: "New (dialnorm -31, no DRC)");
        DdpAtmosSidecar.TrackMatch? ByStream(string? p, int idx) => p == MediaPath && idx == 1001 ? variant : null;
        DdpAtmosSidecar.TrackMatch? ByTrack(string? p, int idx) => null;
        static string BuildUrl(string key, bool edl) => DdpAtmosSidecar.BuildUrl("http://127.0.0.1:8098", key, edl);

        for (var seg = 0; seg < 2; seg++)
        {
            var req = new HlsVideoRequestDto
            {
                DeviceId = "gtv-streamer",
                PlaySessionId = "session-rpo",
                AudioStreamIndex = 1001,
                AudioCodec = "copy"
            };
            using var state = new StreamState(
                new Mock<IMediaSourceManager>().Object,
                TranscodingJobType.Hls,
                new Mock<ITranscodeManager>().Object)
            {
                Request = req,
                MediaSource = sharedMediaSource,
                IsInputVideo = true
            };

            var (singleAudio, ddpOverride) = StreamingHelpers.ApplySingleAudioAndDdpAtmos(
                state, req, sharedMediaSource, ByStream, ByTrack, BuildUrl, () => false);

            Assert.True(singleAudio);
            Assert.NotNull(ddpOverride);
            Assert.Equal(1001, req.AudioStreamIndex);
            Assert.Equal(1001, ddpOverride!.Index);
            Assert.Equal(1, state.ExternalAudioStreamIndex);
            Assert.Equal(1, sharedMediaSource.MediaStreams[1].Index);
            Assert.Equal("truehd", sharedMediaSource.MediaStreams[1].Codec);
        }
    }
}

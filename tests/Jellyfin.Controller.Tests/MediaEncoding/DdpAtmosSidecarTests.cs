using System;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Controller.Tests.MediaEncoding;

public class DdpAtmosSidecarTests
{
    private const string SampleIndexJson = """
        {
          "version": 1,
          "count": 2,
          "entries": {
            "kids/Aladdin (2019) [tmdbid-420817]/Aladdin (2019) [tmdbid-420817].mkv": {
              "mka_key": "kids/Aladdin (2019) [tmdbid-420817]/Aladdin (2019) [tmdbid-420817].mka",
              "size_bytes": 983684965,
              "bitrate_kbps": 1024,
              "tracks": [
                { "src_stream_index": 1, "mka_track_index": 0, "language": "eng", "delay_ms": 0 }
              ]
            },
            "dad/Ghost in the Shell (1995) [tmdbid-9323]/Ghost in the Shell (1995) [tmdbid-9323].mkv": {
              "mka_key": "dad/Ghost in the Shell (1995) [tmdbid-9323]/Ghost in the Shell (1995) [tmdbid-9323].mka",
              "size_bytes": 1270428255,
              "bitrate_kbps": 1024,
              "tracks": [
                { "src_stream_index": 3, "mka_track_index": 0, "language": "jpn", "delay_ms": 0 },
                { "src_stream_index": 1, "mka_track_index": 1, "language": "eng", "delay_ms": 0 }
              ]
            }
          }
        }
        """;

    [Fact]
    public void ParseIndex_And_Match_SingleAndMultiTrack()
    {
        var entries = DdpAtmosSidecar.ParseIndex(SampleIndexJson);
        Assert.Equal(2, entries.Count);

        var aladdinRel = DdpAtmosSidecar.ToRelativePath("/media/movies/kids/Aladdin (2019) [tmdbid-420817]/Aladdin (2019) [tmdbid-420817].mkv");
        Assert.Equal("kids/Aladdin (2019) [tmdbid-420817]/Aladdin (2019) [tmdbid-420817].mkv", aladdinRel);

        var m1 = DdpAtmosSidecar.Match(entries, aladdinRel!, 1);
        Assert.NotNull(m1);
        Assert.Equal(0, m1!.MkaTrackIndex);
        Assert.Equal(1024, m1.BitrateKbps);
        Assert.Null(DdpAtmosSidecar.Match(entries, aladdinRel!, 2));

        var gitsRel = DdpAtmosSidecar.ToRelativePath("/media/movies/dad/Ghost in the Shell (1995) [tmdbid-9323]/Ghost in the Shell (1995) [tmdbid-9323].mkv");
        var gitsJpn = DdpAtmosSidecar.Match(entries, gitsRel!, 3);
        var gitsEng = DdpAtmosSidecar.Match(entries, gitsRel!, 1);
        Assert.NotNull(gitsJpn);
        Assert.NotNull(gitsEng);
        Assert.Equal(0, gitsJpn!.MkaTrackIndex);
        Assert.Equal("jpn", gitsJpn.Language);
        Assert.Equal(1, gitsEng!.MkaTrackIndex);
        Assert.Equal("eng", gitsEng.Language);
    }

    [Fact]
    public void BuildUrl_EncodesSegmentsAndEdlQuery()
    {
        var url = DdpAtmosSidecar.BuildUrl("http://127.0.0.1:8098/", "dad/TÁR (2022) [tmdbid-817758]/TÁR (2022) [tmdbid-817758].mka", withEdl: true);
        Assert.StartsWith("http://127.0.0.1:8098/mka/dad/", url, StringComparison.Ordinal);
        Assert.EndsWith("?edl=1", url, StringComparison.Ordinal);
        Assert.DoesNotContain(" ", url, StringComparison.Ordinal);
        Assert.DoesNotContain("[", url, StringComparison.Ordinal);

        var urlNoEdl = DdpAtmosSidecar.BuildUrl("http://127.0.0.1:8098", "kids/a.mka", withEdl: false);
        Assert.Equal("http://127.0.0.1:8098/mka/kids/a.mka", urlNoEdl);
    }

    [Fact]
    public void CloneForDto_PreservesIndexAndDoesNotLeakExternalFlag()
    {
        var orig = new MediaStream
        {
            Type = MediaStreamType.Audio,
            Index = 1,
            Codec = "truehd",
            Profile = "Dolby TrueHD + Dolby Atmos",
            Channels = 8,
            Language = "eng",
            IsDefault = true
        };
        var match = new DdpAtmosSidecar.TrackMatch("kids/a.mka", 0, 1024, "eng", 0);
        var dto = DdpAtmosSidecar.CloneForDto(orig, match);

        Assert.Equal(1, dto.Index);
        Assert.Equal("eac3", dto.Codec);
        Assert.Equal("Dolby Digital Plus + Dolby Atmos", dto.Profile);
        Assert.Equal(6, dto.Channels);
        Assert.Equal(1024000, dto.BitRate);
        Assert.False(dto.IsExternal);
        Assert.Null(dto.Path);
        Assert.Contains("Dolby Digital Plus + Dolby Atmos", dto.DisplayTitle, StringComparison.Ordinal);
        Assert.DoesNotContain("External", dto.DisplayTitle, StringComparison.Ordinal);
        // Original stream must remain completely untouched (for Ugoos / Web).
        Assert.Equal("truehd", orig.Codec);
        Assert.Equal(8, orig.Channels);
    }

    [Fact]
    public void CloneForStreaming_DoesNotShiftInternalSubtitleFindIndex()
    {
        var video = new MediaStream { Type = MediaStreamType.Video, Index = 0 };
        var audio = new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "truehd" };
        var sub = new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Codec = "pgssub" };
        var match = new DdpAtmosSidecar.TrackMatch("dad/gits.mka", 1, 1024, "eng", 0, 1, 1001, "New (dialnorm -31, no DRC)");

        var clonedAudio = DdpAtmosSidecar.CloneForStreaming(audio, match);
        var streams = new[] { video, clonedAudio, sub };

        Assert.Equal(1001, clonedAudio.Index);
        Assert.Equal(2, EncodingHelper.FindIndex(streams, sub));
    }

    [Fact]
    public void ParseIndex_And_MatchAll_MultiVariantSameSourceStream()
    {
        const string VariantJson = """
            {
              "version": 1,
              "count": 1,
              "entries": {
                "parents/Ready Player One (2018) [tmdbid-333339]/Ready Player One (2018) [tmdbid-333339].mkv": {
                  "mka_key": "parents/Ready Player One (2018) [tmdbid-333339]/Ready Player One (2018) [tmdbid-333339].mka",
                  "size_bytes": 2150000000,
                  "bitrate_kbps": 1024,
                  "tracks": [
                    { "src_stream_index": 1, "mka_track_index": 0, "language": "eng", "delay_ms": 0, "title": "Old (dialnorm -24, DRC)" },
                    { "src_stream_index": 1, "mka_track_index": 1, "language": "eng", "delay_ms": 0, "stream_index": 1001, "title": "New (dialnorm -31, no DRC)" }
                  ]
                }
              }
            }
            """;

        var entries = DdpAtmosSidecar.ParseIndex(VariantJson);
        var rel = "parents/Ready Player One (2018) [tmdbid-333339]/Ready Player One (2018) [tmdbid-333339].mkv";

        var all = DdpAtmosSidecar.MatchAll(entries, rel, 1);
        Assert.Equal(2, all.Count);
        Assert.Equal(0, all[0].MkaTrackIndex);
        Assert.Equal(1, all[0].StreamIndex);
        Assert.Equal("Old (dialnorm -24, DRC)", all[0].Title);
        Assert.Equal(1, all[1].MkaTrackIndex);
        Assert.Equal(1001, all[1].StreamIndex);
        Assert.Equal("New (dialnorm -31, no DRC)", all[1].Title);

        var byIdx = DdpAtmosSidecar.MatchByStreamIndex(entries, rel, 1001);
        Assert.NotNull(byIdx);
        Assert.Equal(1, byIdx!.SrcStreamIndex);
        Assert.Equal(1, byIdx.MkaTrackIndex);

        var orig = new MediaStream
        {
            Type = MediaStreamType.Audio,
            Index = 1,
            Codec = "truehd",
            Language = "eng",
            IsDefault = true
        };
        var dtoOld = DdpAtmosSidecar.CloneForDto(orig, all[0]);
        var dtoNew = DdpAtmosSidecar.CloneForDto(orig, all[1]);

        Assert.Equal(1, dtoOld.Index);
        Assert.True(dtoOld.IsDefault);
        Assert.StartsWith("Old (dialnorm -24, DRC)", dtoOld.DisplayTitle, StringComparison.Ordinal);

        Assert.Equal(1001, dtoNew.Index);
        Assert.False(dtoNew.IsDefault);
        Assert.StartsWith("New (dialnorm -31, no DRC)", dtoNew.DisplayTitle, StringComparison.Ordinal);
        Assert.DoesNotContain("Default", dtoNew.DisplayTitle, StringComparison.Ordinal);
    }
}

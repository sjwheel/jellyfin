using System;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Controller.Tests.MediaEncoding;

public class EncodingHelperAudioFilterTests
{
    private static EncodingJobInfo MakeJob(
        TranscodingJobType jobType = TranscodingJobType.Hls,
        string outputAudioCodec = "eac3",
        long? startTimeTicks = null,
        string sourceAudioCodec = "truehd")
    {
        return new EncodingJobInfo(jobType)
        {
            BaseRequest = new BaseEncodingJobOptions { StartTimeTicks = startTimeTicks },
            AudioStream = new MediaStream { Type = MediaStreamType.Audio, Index = 3, Codec = sourceAudioCodec, Channels = 6 },
            OutputAudioCodec = outputAudioCodec,
            OutputAudioChannels = 6
        };
    }

    [Theory]
    [InlineData("eac3", null, "mp4", true)]
    [InlineData("eac3", 0L, "mp4", true)]
    [InlineData("ac3", 0L, "mp4", true)]
    [InlineData("EAC3", 0L, "MP4", true)]
    [InlineData("eac3", 30_030_000L, "mp4", false)]
    [InlineData("eac3", 0L, "ts", false)]
    [InlineData("eac3", 0L, null, false)]
    [InlineData("aac", 0L, "mp4", false)]
    [InlineData("copy", 0L, "mp4", false)]
    public void ShouldPadLeadingAudioSilence_MatchesExpectedCases(
        string outputCodec,
        long? startTimeTicks,
        string? segmentContainer,
        bool expected)
    {
        var state = MakeJob(
            TranscodingJobType.Hls,
            outputCodec,
            startTimeTicks,
            sourceAudioCodec: outputCodec == "copy" ? "eac3" : "truehd");

        Assert.Equal(expected, EncodingHelper.ShouldPadLeadingAudioSilence(state, segmentContainer));
    }

    [Fact]
    public void ShouldPadLeadingAudioSilence_FalseForProgressive()
    {
        var state = MakeJob(TranscodingJobType.Progressive, "eac3", 0);
        Assert.False(EncodingHelper.ShouldPadLeadingAudioSilence(state, "mp4"));
    }

    [Fact]
    public void GetAudioFilterParam_PrependsAresampleBeforeEdlAndAvOffset()
    {
        var state = MakeJob(TranscodingJobType.Hls, "eac3", 0);
        state.EdlMuteWindows = new[] { new EdlMuteWindow(567.277, 567.657) };
        state.AvOffsetMs = -20;

        var helper = new EncodingHelper(null!, null!, null!, null!, null!, null!);
        var af = helper.GetAudioFilterParam(state, new EncodingOptions(), "mp4");

        Assert.Equal(
            " -af \"aresample=first_pts=0:min_comp=0.1,volume=enable='between(t,567.277,567.657)':volume=0,asetpts=PTS-0.020/TB\"",
            af);
    }

    [Fact]
    public void GetAudioFilterParam_OmitsAresampleOnSeek()
    {
        var state = MakeJob(TranscodingJobType.Hls, "eac3", TimeSpan.FromMinutes(45).Ticks);
        state.EdlMuteWindows = new[] { new EdlMuteWindow(567.277, 567.657) };

        var helper = new EncodingHelper(null!, null!, null!, null!, null!, null!);
        var af = helper.GetAudioFilterParam(state, new EncodingOptions(), "mp4");

        Assert.Equal(
            " -af \"volume=enable='between(t,567.277,567.657)':volume=0\"",
            af);
    }
}

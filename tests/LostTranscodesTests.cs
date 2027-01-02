using System.Diagnostics;
using System.Reflection;
using Jellyfin.Plugin.Shared.Cpu;
using Jellyfin.Plugin.StreamMonitor.Services;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamMonitor.Tests;

public sealed class LostTranscodesTests : IDisposable
{
    private const string Output = "/var/cache/jellyfin/transcodes/3da4.m3u8";
    private const string Item = "4020a31d89f92d7ea973e89543c15fc8";

    private readonly Process _process = Process.Start(new ProcessStartInfo("sleep", "60"))!;
    private readonly TranscodingJob _job;
    private readonly List<FfmpegUse> _ffmpegs;
    private readonly LostTranscodes _lost;
    private readonly SessionInfo _ipad = Session("ipad");

    public LostTranscodesTests()
    {
        _process.StartInfo.Arguments = "-i file:\"/tv/a.mp4\" -codec:v:0 libx264 -codec:a:0 copy -f hls -y \"" + Output + "\"";
        _job = new TranscodingJob(NullLogger<TranscodingJob>.Instance)
        {
            Path = Output, Type = TranscodingJobType.Hls, Process = _process, DeviceId = "ipad", PlaySessionId = "new", MediaSource = new MediaSourceInfo { Id = Item }
        };
        _ffmpegs = [new(1, 5, "ffmpeg -i pipe:0 -f mpegts pipe:1 "), new(_process.Id, 21, $"ffmpeg -i file:/tv/a.mp4 -codec:v:0 libx264 -codec:a:0 copy -f hls -y {Output} ")];
        var manager = DispatchProxy.Create<ITranscodeManager, Jobs>();
        ((Jobs)(object)manager).Job = _job;
        _lost = new LostTranscodes(manager);
    }

    [Fact]
    public void AnAppThatReloadedIntoATranscode_IsNotShownAsDirectPlay()
    {
        var r = Row(-11);
        _lost.Correct(r, _ipad, _ffmpegs);
        Assert.True(r.Transcoded);
        Assert.Equal((null, false, "aac", true), (r.VideoCodec, r.VideoDirect, r.AudioCodec, r.AudioDirect));
        StreamCpu.Fill([r], new CpuReading(true, 25, 4, _ffmpegs), id => id == "new" ? _process.Id : null, _ => null);
        Assert.Equal((21, false), (r.Cpu, r.NoFfmpeg));

        // Jellyfin repeats the app's old report.
        r.SetMethod("DirectPlay");
        Assert.Equal("Transcode", r.Method);
    }

    [Fact]
    public void WhatJellyfinSaysOfItIsKept_AlsoWhenItsFfmpegIsDone()
    {
        var start = Row(-11).Start;
        _ipad.TranscodingInfo = new TranscodingInfo { VideoCodec = "h264", AudioCodec = "aac", IsAudioDirect = true, Height = 480, Bitrate = 2853260 };
        _lost.Correct(Row(-11, start), _ipad, _ffmpegs);
        _ipad.TranscodingInfo = null;
        var r = Row(-11, start);
        _lost.Correct(r, _ipad, []);
        Assert.True(r.Transcoded);
        Assert.Equal(("h264", 480, 2853260), (r.VideoCodec, r.Height, r.Bitrate));

        var next = Row(60);
        _lost.Correct(next, _ipad, []);
        Assert.Equal("DirectPlay", next.Method);
    }

    [Fact]
    public void AnotherDevicesOrAnotherFilesOrAnEarlierTranscode_IsNotTaken()
    {
        var other = Row(-11);
        _lost.Correct(other, Session("tv"), _ffmpegs);
        var earlier = Row(60); // the device plays it again, and its previous ffmpeg hasn't ended yet
        _lost.Correct(earlier, _ipad, _ffmpegs);
        _job.MediaSource!.Id = "other";
        var file = Row(-11);
        _lost.Correct(file, _ipad, _ffmpegs);
        Assert.All([other, earlier, file], r => Assert.Equal(("DirectPlay", null, true), (r.Method, r.TranscodeId, r.VideoDirect)));
    }

    public void Dispose()
    {
        _process.Kill();
        _process.Dispose();
    }

    private static SessionInfo Session(string device) => new(null!, NullLogger.Instance) { Id = device, DeviceId = device, PlayState = new PlayerStateInfo { MediaSourceId = Item } };

    private StreamRecord Row(int secondsAfterTheTranscode, DateTime? start = null)
    {
        var r = new StreamRecord
        {
            Id = "ipad|" + Item, ItemId = Item, Kind = StreamKinds.Episode, PlaySessionId = "old", VideoCodec = "h264", VideoDirect = true, AudioCodec = "aac", AudioDirect = true,
            Start = start ?? _process.StartTime.ToUniversalTime().AddSeconds(secondsAfterTheTranscode)
        };
        r.SetMethod("DirectPlay");
        return r;
    }

    public class Jobs : DispatchProxy
    {
        public TranscodingJob Job { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name == nameof(ITranscodeManager.GetTranscodingJob)
            && (args!.Length == 1 ? (string?)args[0] == Job.PlaySessionId : (string?)args[0] == Job.Path && (TranscodingJobType)args[1]! == Job.Type) ? Job : null;
    }
}

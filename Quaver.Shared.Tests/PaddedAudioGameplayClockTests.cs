using System.Runtime.InteropServices;
using ManagedBass;
using ManagedBass.Fx;
using Microsoft.Xna.Framework;
using Quaver.Shared.Gameplay.Clocks;
using Wobble.Audio;
using Wobble.Audio.Tracks;
using Xunit;
using LinuxLibrary = Wobble.Platform.Linux.NativeLibrary;

namespace Quaver.Shared.Tests;

public sealed class PaddedAudioGameplayClockTests : IClassFixture<PaddedAudioGameplayClockTests.Device>
{
    private const int BytesPerMs = 48 * 2 * sizeof(short);
    private readonly Device device;

    public PaddedAudioGameplayClockTests(Device device) => this.device = device;

    /// <summary>
    ///     Exercise the native decoder without opening a speaker. The source is a one-second
    ///     PCM test buffer with byte markers at the beginning, middle and end.
    /// </summary>
    public sealed class Device : IDisposable
    {
        public string Path { get; } = System.IO.Path.GetTempFileName();
        public byte[] Data { get; } = new byte[BytesPerMs * 1000];

        public Device()
        {
            if (!OperatingSystem.IsMacOS())
            {
                var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "x64");
                if (OperatingSystem.IsLinux())
                    LinuxLibrary.Load(System.IO.Path.Combine(dir, "libbass.so"),
                        LinuxLibrary.LoadFlags.RTLD_LAZY | LinuxLibrary.LoadFlags.RTLD_GLOBAL);

                foreach (var assembly in new[] { typeof(Bass).Assembly, typeof(BassFx).Assembly })
                    NativeLibrary.SetDllImportResolver(assembly, (name, _, _) =>
                    {
                        if (name is not ("bass" or "bass_fx"))
                            return IntPtr.Zero;
                        var file = OperatingSystem.IsWindows() ? name + ".dll" : "lib" + name + ".so";
                        return NativeLibrary.Load(System.IO.Path.Combine(dir, file));
                    });
            }

            Data[0] = 1;
            Data[BytesPerMs * 500] = 2;
            Data[^1] = 3;
            using var writer = new BinaryWriter(File.Create(Path));
            writer.Write("RIFF"u8);
            writer.Write(Data.Length + 36);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)2);
            writer.Write(48000);
            writer.Write(BytesPerMs * 1000);
            writer.Write((short)4);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(Data.Length);
            writer.Write(Data);
            AudioManager.Initialize(null, null, 0);
        }

        public void Dispose()
        {
            AudioManager.Tracks.Clear();
            Bass.Free();
            File.Delete(Path);
        }
    }

    [Theory]
    [InlineData(100, 250)]
    [InlineData(0, 0)]
    public void VirtualWavePreservesEverySourceByte(int prefix, int suffix)
    {
        using var track = new AudioTrack(device.Path, new AudioPadding(prefix, suffix));
        Assert.Equal(prefix, track.Padding.Prefix);
        Assert.Equal(suffix, track.Padding.Suffix);
        Assert.Equal(1000, track.ContentLength, 6);
        Assert.Equal(prefix + 1000 + suffix, track.Length, 6);
        var source = BassFx.TempoGetSource(track.Stream);
        var expected = new byte[(prefix + 1000 + suffix) * BytesPerMs];
        device.Data.CopyTo(expected, prefix * BytesPerMs);
        Assert.Equal(expected.Length, Bass.ChannelGetLength(source));
        var actual = new byte[expected.Length];
        Assert.Equal(actual.Length, Bass.ChannelGetData(source, actual, actual.Length));
        Assert.Equal(expected, actual);

        var slice = new byte[BytesPerMs];
        foreach (var time in new[] { prefix + 999, prefix, prefix + 500, 0 })
        {
            Assert.True(Bass.ChannelSetPosition(source, time * BytesPerMs));
            Assert.Equal(slice.Length, Bass.ChannelGetData(source, slice, slice.Length));
            Assert.True(slice.AsSpan().SequenceEqual(expected.AsSpan(time * BytesPerMs, slice.Length)));
        }
    }

    [Fact]
    public void DisposingTrackReleasesBothOutputAndVirtualWave()
    {
        var track = new AudioTrack(device.Path, new AudioPadding(200, 500));
        Assert.False(track.AutoDispose);
        var output = track.Stream;
        var source = BassFx.TempoGetSource(output);
        Assert.NotEqual(0, source);
        track.Dispose();
        track.Dispose();
        Assert.Equal(-1, Bass.ChannelGetLength(output));
        Assert.Equal(-1, Bass.ChannelGetLength(source));
    }

    [Fact]
    public void OrdinaryTrackStillUsesItsOriginalTimeline()
    {
        using var track = new AudioTrack(device.Path);
        Assert.True(track.AutoDispose);
        Assert.Equal(default, track.Padding);
        Assert.Equal(1000, track.Length, 6);
        Assert.Equal(track.Length, track.ContentLength);
        track.Seek(250);
        Assert.Equal(250, track.Time, 6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MemorySourcesExposeFrameAlignedPaddingAndStreamSeekEvents(bool useStream)
    {
        var bytes = File.ReadAllBytes(device.Path);
        var padding = new AudioPadding(100.003, 200.004);
        using var input = new MemoryStream(bytes);
        using IAudioTrack track = useStream ? new AudioTrack(input, padding) : new AudioTrack(bytes, padding);
        Assert.Contains(track, AudioManager.Tracks);
        Assert.Equal(100, track.Padding.Prefix);
        Assert.Equal(200, track.Padding.Suffix);
        double? seekTime = null;
        track.Seeked += (_, e) => seekTime = e.CurrentTime;
        var clock = new PaddedAudioGameplayClock(track, -50);
        Assert.Equal(-50, clock.RawTime);
        Assert.Equal(50, seekTime);
        clock.Seek(1100);
        Assert.Equal(1200, seekTime);
        Assert.Equal(1100, clock.RawTime);
        Assert.Equal(1000, clock.SongLength, 6);
        Assert.Equal(1200, clock.EndTime, 6);
    }

    [Theory]
    [InlineData(0.75)]
    [InlineData(1)]
    [InlineData(1.5)]
    public void TempoAndSeeksUseMapMilliseconds(double rate)
    {
        using var track = new AudioTrack(device.Path, new AudioPadding(5000, 5000));
        track.ApplyRate(false);
        var clock = new PaddedAudioGameplayClock(track, -3000 * rate);
        clock.SetRate(rate);
        Assert.Equal(-5000, clock.StartTime);
        Assert.Equal(1000, clock.SongLength);
        Assert.Equal(6000, clock.EndTime);
        Assert.Equal(rate, clock.Rate);
        Read(track, clock, 3000);
        Assert.Equal(0, clock.RawTime, 5);

        foreach (var time in new[] { 500, 1200, -2000, 0, -5000 })
        {
            clock.Seek(time);
            Assert.Equal(time * BytesPerMs + 5000L * BytesPerMs, Bass.ChannelGetPosition(track.Stream));
            Read(track, clock, 100);
            Assert.Equal(time + 100 * rate, clock.RawTime, 5);
        }

        clock.SetRate(1);
        clock.Seek(-100);
        Read(track, clock, 200);
        Assert.Equal(100, clock.RawTime, 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Seek(-5001));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Seek(6001));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.SetRate(0));
    }

    [Fact]
    public void RateChangesKeepCurrentPositionAndSeekCanReachBothEnds()
    {
        using var track = new AudioTrack(device.Path, new AudioPadding(2000, 1000));
        track.ApplyRate(false);
        var clock = new PaddedAudioGameplayClock(track, -2000);
        Read(track, clock, 500);
        clock.SetRate(1.5);
        clock.Update(new GameTime());
        Assert.Equal(-1500, clock.RawTime, 5);
        Read(track, clock, 1000);
        Assert.Equal(0, clock.RawTime, 5);
        clock.SetRate(0.75);
        Read(track, clock, 1000);
        Assert.Equal(750, clock.RawTime, 5);
        clock.Seek(clock.EndTime - 1000d / 48000);
        Assert.Equal(4000L * BytesPerMs - 4, Bass.ChannelGetPosition(track.Stream));
        clock.Seek(clock.EndTime);
        clock.Update(new GameTime());
        Assert.Equal(clock.EndTime, clock.RawTime);
        clock.Seek(clock.StartTime);
        Read(track, clock, 100);
        Assert.Equal(-1925, clock.RawTime, 5);
    }

    [Fact]
    public void PitchModeChangesFrequencyWithoutMovingOrigin()
    {
        using var track = new AudioTrack(device.Path, new AudioPadding(2000, 1000));
        track.ApplyRate(true);
        var clock = new PaddedAudioGameplayClock(track, -500);
        clock.SetRate(1.5);
        Assert.Equal(72000, Bass.ChannelGetAttribute(track.Stream, ChannelAttribute.Frequency));
        Assert.Equal(0, Bass.ChannelGetAttribute(track.Stream, ChannelAttribute.Tempo));
        clock.Update(new GameTime());
        Assert.Equal(-500, clock.RawTime, 5);
        clock.Seek(1250);
        Assert.Equal(3250L * BytesPerMs, Bass.ChannelGetPosition(track.Stream));
    }

    private static void Read(IAudioTrack track, PaddedAudioGameplayClock clock, int milliseconds)
    {
        var block = new byte[100 * BytesPerMs];
        for (var i = 0; i < milliseconds; i += 100)
            Assert.Equal(block.Length, Bass.ChannelGetData(track.Stream, block, block.Length));
        clock.Update(new GameTime());
    }
}

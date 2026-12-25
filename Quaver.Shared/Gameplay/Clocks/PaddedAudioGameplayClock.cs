using System;
using Microsoft.Xna.Framework;
using Wobble.Audio.Tracks;

namespace Quaver.Shared.Gameplay.Clocks;

/// <summary>
///     Maps a caller-owned track's stream time to map milliseconds. Zero is the
///     first frame of the original audio, regardless of the playback rate.
/// </summary>
internal sealed class PaddedAudioGameplayClock : IGameplayClock, IGameplayPlayback
{
    private readonly IAudioTrack track;
    private bool playing;

    public double RawTime { get; private set; }
    public double Rate => track.Rate;
    public double StartTime => -track.Padding.Prefix;
    public double EndTime => track.Length - track.Padding.Prefix;
    public double SongLength => track.ContentLength;

    public PaddedAudioGameplayClock(IAudioTrack track, double startTime = 0)
    {
        this.track = track;
        Seek(startTime);
    }

    public void Play()
    {
        if (playing || RawTime >= EndTime)
            return;
        track.Play();
        playing = true;
    }

    public void Pause()
    {
        if (playing && track.IsPlaying)
            track.Pause();
        playing = false;
    }

    public void Seek(double time)
    {
        if (!double.IsFinite(time) || time < StartTime || time > EndTime)
            throw new ArgumentOutOfRangeException(nameof(time));

        // The end is exclusive. Preserve playback intent for a subsequent seek back.
        if (time == EndTime)
        {
            if (playing && track.IsPlaying)
                track.Pause();
        }
        else
        {
            track.Seek(time - StartTime);
            if (playing && !track.IsPlaying)
                track.Play();
        }
        RawTime = time;
    }

    public void SetRate(double rate)
    {
        var value = (float)rate;
        if (!float.IsFinite(value) || value <= 0)
            throw new ArgumentOutOfRangeException(nameof(rate));
        if (value != track.Rate)
            track.Rate = value;
    }

    public void Update(GameTime gameTime)
    {
        RawTime = Math.Clamp(track.Time + StartTime, RawTime, EndTime);
    }
}

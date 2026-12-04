namespace ProjectEcho.Core.Transcription;

/// <summary>
/// Loudness of the 16 kHz recognition audio in 20 ms frames (M3.3). It is used only to move a word or subtitle start
/// later, to where sound clearly begins after a silence of at least 240 ms, keeping 100 ms before it. Of several such
/// beginnings before the word's end the first is taken: a DTW end that lands in the next word must not push the start
/// past the word's own sound, and a start that stays a little early is safer for replay than one that cuts speech.
/// When the range begins less than 240 ms after the word before ended, sound right at its start is that word's tail.
/// Otherwise (the first word, or a segment that starts at least 240 ms after the word before) no word is heard before
/// the range, so the time before it counts as silence: sound right at its start is this word's own beginning and nothing
/// moves, and sound after a shorter silence at its start is a beginning too (the start then moves by less than 140 ms:
/// that silence minus the 100 ms kept). A start never moves earlier, never reaches the word's end, and stays put when the
/// audio before it has no clear silence (steady noise, music, crosstalk). A beginning stays loud in 3 of its first 5
/// frames: a sound of one or two frames (a click) does not count, also right at the word's end (the frames after the end
/// decide) or at the end of the audio. Speech detection by loudness is approximate; times stay "approximate".
/// </summary>
internal sealed class SpeechEnergy
{
    internal const string Policy = "m3.3-20ms-rms-first-onset-after-240ms-silence-tail-only-within-240ms-of-word-before-30db-below-peak-100ms-preroll-v4";
    internal const int FrameMs = 20, SamplesPerFrame = 320, PrerollMs = 100;
    internal const int MinimumSilenceFrames = 12;       // 240 ms
    private const int AnalysisFrames = 1500;            // look back at most 30 s before a word's end
    private const int SustainFrames = 5, SustainLoud = 3; // a beginning stays loud for 3 of its first 5 frames
    private const double RelativeThresholdDb = 30, MinimumContrastDb = 20, SpeechFloorDb = -55, NoiseMarginDb = 6, SilenceDb = -120;
    internal const long MaximumDurationMs = 24L * 60 * 60 * 1000;

    private readonly float[] levels;

    internal SpeechEnergy(float[] levels) => this.levels = levels;

    internal int FrameCount => levels.Length;

    internal float Level(int frame) => levels[frame];

    /// <summary>
    /// The time sound begins, for a word that ends at <paramref name="endMs"/>, after the first clear silence at or after
    /// <paramref name="startMs"/> (within the last 30 s); null when no sound follows a clear silence in that range.
    /// <paramref name="afterWord"/>: the range begins less than 240 ms after the word before ended, so sound right at its
    /// start may be that word's tail. Without it the time before the range counts as 240 ms of silence.
    /// </summary>
    internal long? FindOnset(long startMs, long endMs, bool afterWord = true)
    {
        if (startMs < 0 || endMs <= startMs || levels.Length == 0) return null;
        int first = (int)Math.Min(startMs / FrameMs, levels.Length), last = (int)Math.Min((endMs - 1) / FrameMs, levels.Length - 1);
        first = Math.Max(first, last - AnalysisFrames);
        if (last - first < MinimumSilenceFrames) return null;
        int count = last - first + 1;
        var window = levels.AsSpan(first, count);
        float reference = float.MinValue;
        foreach (float level in window) reference = Math.Max(reference, level);
        var sorted = window.ToArray(); Array.Sort(sorted);
        float noise = sorted[count / 10];
        if (reference < SpeechFloorDb || reference - noise < MinimumContrastDb) return null;
        double threshold = Math.Max(reference - RelativeThresholdDb, noise + NoiseMarginDb);
        // After a word, a sound right at the start is its tail; only a sound after a clear silence begins this one. With
        // no word heard before the range, the time before it is that silence.
        int silent = afterWord ? 0 : MinimumSilenceFrames;
        for (int index = first; index <= last; index++)
        {
            bool loud = levels[index] >= threshold;
            if (loud && silent >= MinimumSilenceFrames)
            {
                if (Sustained(index, threshold)) return (long)index * FrameMs;
                silent++; // a click inside the silence is part of it
                continue;
            }
            silent = loud ? 0 : silent + 1;
        }
        return null;
    }

    // Loud in 3 of the 5 frames from here; the frames after the word's end count too (a word's sound outlasts its DTW
    // end), so a click right at the end is not taken for a beginning. The end of the audio leaves fewer frames to look
    // at but not fewer to be loud: a sound too short to tell from a click is never a beginning.
    private bool Sustained(int index, double threshold)
    {
        int end = Math.Min(index + SustainFrames - 1, levels.Length - 1), loud = 0;
        for (int frame = index; frame <= end; frame++) if (levels[frame] >= threshold) loud++;
        return loud >= SustainLoud;
    }

    /// <summary>Collects frame levels while the WAV data is read once for validation.</summary>
    internal sealed class Builder
    {
        private readonly float[] levels;
        private int frame, samples, carry = -1;
        private double sum;

        internal Builder(long dataBytes) => levels = new float[checked((int)((dataBytes / 2 + SamplesPerFrame - 1) / SamplesPerFrame))];

        internal static bool Fits(long dataBytes) => dataBytes / 32 <= MaximumDurationMs;

        internal void Add(ReadOnlySpan<byte> bytes)
        {
            int index = 0;
            if (carry >= 0 && bytes.Length > 0) { Sample((short)(carry | bytes[0] << 8)); carry = -1; index = 1; }
            for (; index + 1 < bytes.Length; index += 2) Sample((short)(bytes[index] | bytes[index + 1] << 8));
            if (index < bytes.Length) carry = bytes[index];
        }

        private void Sample(short value)
        {
            sum += (double)value * value;
            if (++samples == SamplesPerFrame) Flush();
        }

        private void Flush()
        {
            if (samples == 0 || frame >= levels.Length) return;
            double meanSquare = sum / samples / (32768.0 * 32768.0);
            levels[frame++] = meanSquare <= 0 ? (float)SilenceDb : (float)Math.Max(SilenceDb, 10 * Math.Log10(meanSquare));
            sum = 0; samples = 0;
        }

        internal SpeechEnergy Complete() { Flush(); return new(levels); }
    }
}

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ProjectEcho.Core.Transcription;

/// <summary>
/// One word of a raw Whisper segment (M3.3): units <see cref="First"/>..<see cref="Last"/> of the segment, spaces and
/// punctuation included; <see cref="CoreFirst"/>..<see cref="CoreLast"/> leave out leading spaces and the punctuation
/// that only rides along. <see cref="PunctuationEndMs"/> is the time of trailing punctuation (at least the end).
/// </summary>
internal sealed record WhisperWord(string Text, int First, int Last, int CoreFirst, int CoreLast, long StartMs, long EndMs,
    long PunctuationEndMs, double? Probability, bool StartFromOnset);

/// <summary>
/// A raw segment with its words; <see cref="Words"/> is null when the segment has no word times that could be checked
/// (its tokens are missing, do not spell its text, or their times are not usable). <see cref="Cue"/> is the cue of the
/// recognition's SRT it was checked against.
/// </summary>
internal sealed record WhisperTimedSegment(WhisperJsonSegment Raw, IReadOnlyList<WhisperWord>? Words, bool Dtw, TranscriptSegment Cue);

/// <summary>
/// Word times of one recognition run, shared by subtitle splitting and the word-level JSON (M3.3).
/// The token JSON must match the run's SRT cue for cue (count, text, times), as the subtitles require; otherwise there
/// are no word times at all. A segment has words only when its tokens spell its text and their times pass the checks
/// below; its text is kept either way.
/// With DTW, a token's DTW time is about where that token ends: a word ends at the DTW time of its last token (trailing
/// punctuation does not extend it) and starts where the word before it ended; the first word of a segment starts no
/// earlier than the segment, and when the segment starts at or after that word's end, the start is that end unless the
/// audio finds the beginning after the word before (at most a second before the segment; a beginning found less than
/// 100 ms into that second starts the word at the second's start). Without usable DTW the raw token offsets are used,
/// and a token's own start is never looked before. Either way a start then moves later to the sound after a clear
/// silence when the recognition audio was available (<see cref="SpeechEnergy"/>).
/// Checks: DTW times never go back, lie within a second of the segment's raw times and inside the audio; token times are
/// in order inside the segment (cues with unusable raw times: the subtitles' own-token recovery rule). A time up to
/// 250 ms past the audio end is cut to it, as the final subtitle is. A segment that fails gives no words and does not
/// affect later ones; words of a recovered cue do not bound the words after them either, and nor does a word that ends
/// more than a second into the next segment (overlapping raw segments keep their own times, as their subtitles do; with
/// token times or DTW alike, that segment's first word then starts as the first word of a run does). Every word time
/// thus lies within a second of its own segment's raw times. Nothing is
/// derived from text length, and within a segment words never overlap or go back in time. A word's probability is the
/// mean of its tokens' when every one of them has a valid one.
/// </summary>
internal sealed class WhisperWordTimeline
{
    internal const string Policy = "m3.3-words-checked-against-srt-dtw-end-start-after-previous-word-audio-onset-v4";
    /// <summary>How far a DTW time may lie outside its segment's raw times (seen in real runs: up to 0.5 s past the end).</summary>
    internal const long DtwSlackMs = 1000;
    internal const string MismatchMessage = "这次识别的 token 输出（whisper-output.json）与字幕原稿对不上（段数、文字或时间不一致），没有可核对的词级时间。";

    private WhisperWordTimeline(WhisperJsonResult json, IReadOnlyList<WhisperTimedSegment> segments, bool dtwRequested, bool onsetFromAudio, long durationMs)
    {
        Json = json; Segments = segments; DtwRequested = dtwRequested; OnsetFromAudio = onsetFromAudio; DurationMs = durationMs;
    }

    public WhisperJsonResult Json { get; }
    public IReadOnlyList<WhisperTimedSegment> Segments { get; }
    public bool DtwRequested { get; }
    public bool OnsetFromAudio { get; }
    public long DurationMs { get; }
    public int WordCount => Segments.Sum(segment => segment.Words?.Count ?? 0);
    public int WordsWithOnset => Segments.Sum(segment => segment.Words?.Count(word => word.StartFromOnset) ?? 0);
    public int SegmentsWithoutWords => Segments.Count(segment => segment.Words is not { Count: > 0 });
    public int SegmentsWithoutDtw => DtwRequested ? Segments.Count(segment => segment.Words is { Count: > 0 } && !segment.Dtw) : 0;

    /// <summary>"dtw" when every segment with words has DTW times, "token-offsets" when none has, otherwise "mixed".</summary>
    public string TimeSource
    {
        get
        {
            var timed = Segments.Where(segment => segment.Words is { Count: > 0 }).ToArray();
            return timed.Length > 0 && timed.All(segment => segment.Dtw) ? "dtw" : timed.Any(segment => segment.Dtw) ? "mixed" : "token-offsets";
        }
    }

    /// <summary>
    /// Builds the word times of a run from its token JSON and the cues of its SRT (as parsed for the import).
    /// Throws <see cref="InvalidDataException"/> with <see cref="MismatchMessage"/> when the two do not correspond.
    /// </summary>
    internal static WhisperWordTimeline Build(WhisperJsonResult json, IReadOnlyList<TranscriptSegment> cues, bool useDtw, SpeechEnergy? energy,
        long durationMs, CancellationToken token)
    {
        // The correspondence the subtitles require before trusting any token time: one raw segment per cue, same text and times.
        if (json.Segments.Count != cues.Count) throw new InvalidDataException(MismatchMessage);
        for (int index = 0; index < cues.Count; index++)
            if (json.Segments[index].Text.Trim() != cues[index].Text || json.Segments[index].FromMs != cues[index].StartMs ||
                json.Segments[index].ToMs != cues[index].EndMs) throw new InvalidDataException(MismatchMessage);
        var segments = new List<WhisperTimedSegment>(json.Segments.Count);
        long? carried = null; // where the last word of the last ordinary segment with words ended
        for (int index = 0; index < cues.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var raw = json.Segments[index]; var cue = cues[index];
            var groups = raw.Units is { Count: > 0 } found ? Group(found) : [];
            var evidence = Check(raw, cue, index, cues.Count, groups, useDtw, durationMs);
            if (evidence == Evidence.None) { segments.Add(new(raw, null, false, cue)); continue; }
            var words = Words(raw, groups, evidence, evidence == Evidence.Recovered ? null : carried, energy, durationMs);
            segments.Add(new(raw, words, evidence == Evidence.Dtw, cue));
            if (evidence != Evidence.Recovered) carried = words[^1].EndMs;
        }
        return new(json, segments, useDtw, energy is not null, durationMs);
    }

    private enum Evidence { None, Dtw, Tokens, Recovered }

    // Which times of this segment can be checked: DTW, the raw token offsets, the subtitles' recovery of a cue whose own
    // times are unusable, or none.
    private static Evidence Check(WhisperJsonSegment raw, TranscriptSegment cue, int index, int count, List<(int First, int Last)> groups,
        bool useDtw, long durationMs)
    {
        if (raw.Units is not { Count: > 0 } units || groups.Count == 0 || !WhisperTokenJson.Spells(units, raw.Text)) return Evidence.None;
        if (WhisperOverrunTimestamp.RequiresNormalization(cue, index, count, durationMs))
            return WhisperOverrunTimestamp.TryRecover(cue, raw.Text, units, durationMs, out _) ? Evidence.Recovered : Evidence.None;
        if (WhisperZeroDurationTimestamp.IsEligible(cue, durationMs))
            return WhisperZeroDurationTimestamp.TryRecover(cue, raw.Text, units, durationMs, out _) ? Evidence.Recovered : Evidence.None;
        if (cue.StartMs is not long from || cue.EndMs is not long to || to <= from) return Evidence.None;
        long limit = durationMs + WhisperTimestampBoundary.MaximumOverrunMs;
        if (useDtw && groups.All(group => units[Core(units, group).Last].DtwMs is not null) && DtwFits(units, from, to, limit)) return Evidence.Dtw;
        // The token rule of the subtitles: every token in order, inside the cue and the audio.
        long last = from;
        foreach (var unit in units)
            foreach (var span in unit.Spans)
            {
                if (span.FromMs < last || span.ToMs < span.FromMs || span.ToMs > to || span.ToMs > limit) return Evidence.None;
                last = span.ToMs;
            }
        return Evidence.Tokens;
    }

    // Every DTW time of the segment (each joined byte token too): never going back, within a second of the raw times, inside the audio.
    private static bool DtwFits(IReadOnlyList<WhisperTokenUnit> units, long from, long to, long limit)
    {
        long previous = long.MinValue;
        foreach (var unit in units)
            foreach (var span in unit.Spans)
            {
                if (span.DtwMs is not long time) continue;
                if (time < previous || time < from - DtwSlackMs || time > to + DtwSlackMs || time > limit) return false;
                previous = time;
            }
        return true;
    }

    private static List<WhisperWord> Words(WhisperJsonSegment raw, List<(int First, int Last)> groups, Evidence evidence, long? carried,
        SpeechEnergy? energy, long durationMs)
    {
        var units = raw.Units!; bool dtw = evidence == Evidence.Dtw;
        // A word's own end: the DTW time of its last token, or that token's end; the checks keep them in order in a segment.
        long OwnEnd((int First, int Last) group) =>
            Math.Min(dtw ? units[Core(units, group).Last].DtwMs!.Value : units[Core(units, group).Last].ToMs, durationMs);
        // The word before bounds this segment up to a second into it (a DTW end may lie that far past its own segment). A
        // word before that ends later means the raw segments overlap: they contradict each other, and this segment keeps its
        // own checked times (as its subtitle does), whether or not its first word ends after that word: a token's own start
        // is evidence that the bound would erase, and with DTW the first word then starts as the first word of a run does.
        if (carried > raw.FromMs + DtwSlackMs) carried = null;
        var words = new List<WhisperWord>(groups.Count);
        for (int index = 0; index < groups.Count; index++)
        {
            var (first, last) = groups[index];
            var (coreFirst, coreLast) = Core(units, groups[index]);
            // Where the word before ended: in this segment, or the carried end of the segment before.
            long? before = index > 0 ? words[^1].EndMs : carried;
            long end = Math.Max(OwnEnd(groups[index]), before ?? 0);
            long punctuationEnd = coreLast == last ? end :
                Math.Clamp(dtw ? units[last].DtwMs ?? end : units[last].ToMs, end, Math.Max(end, durationMs));
            // The earliest start the evidence allows: the end of the word before and the word's own first token (token
            // times), or for a segment's first word the segment's own start (DTW).
            long own = !dtw ? units[coreFirst].FromMs : index > 0 ? before!.Value : raw.FromMs;
            long floor = Math.Max(before ?? own, own);
            long start = Math.Min(floor, end);
            // The audio moves a start later from the floor. Only DTW leaves a word without a start of its own: a segment
            // that starts at or after its first word's DTW end contradicts it, and then the audio may look from the end of
            // the word before, at most a second before the segment (as far as DTW may lie outside it); without a beginning
            // found there the word starts at its end (neither its segment's start nor the pause before it is used). A
            // token's own start is always the lower bound.
            long from = floor < end ? floor
                : dtw && index == 0 && before is long previous && previous < end ? Math.Max(previous, raw.FromMs - DtwSlackMs) : end;
            // Sound right at the start of the range can be the tail of the word before only when the range begins less
            // than a clear silence (240 ms) after that word's end; with no word before, or later, it is this word's own.
            bool afterWord = before is long ended && from - ended < SpeechEnergy.MinimumSilenceFrames * SpeechEnergy.FrameMs;
            bool onset = false;
            if (energy?.FindOnset(from, end, afterWord) is long sound)
            {
                // A start the sound moves: before the end and not the start already there. In the DTW contradiction the
                // start is otherwise the end, so the bottom of the range counts too (a beginning less than 100 ms into it).
                long moved = Math.Max(from, sound - SpeechEnergy.PrerollMs);
                if (moved < end && moved != start) { start = moved; onset = true; }
            }
            // openai-whisper's word probability, the mean over the word's tokens; only when every one of them had one.
            double probabilitySum = 0; int probabilityCount = 0, tokenCount = 0;
            for (int unit = coreFirst; unit <= coreLast; unit++)
            {
                probabilitySum += units[unit].ProbabilitySum; probabilityCount += units[unit].ProbabilityCount; tokenCount += units[unit].Spans.Count;
            }
            var text = new StringBuilder();
            for (int unit = first; unit <= last; unit++) text.Append(units[unit].Text);
            words.Add(new(text.ToString(), first, last, coreFirst, coreLast, start, end, punctuationEnd,
                probabilityCount > 0 && probabilityCount == tokenCount ? probabilitySum / probabilityCount : null, onset));
        }
        return words;
    }

    // Units without letters, digits or ideographs (spaces, punctuation) do not time a word.
    private static (int First, int Last) Core(IReadOnlyList<WhisperTokenUnit> units, (int First, int Last) group)
    {
        int first = group.First, last = group.Last;
        while (first < group.Last && !IsLexical(units[first].Text)) first++;
        while (last > first && !IsLexical(units[last].Text)) last--;
        return IsLexical(units[first].Text) ? (first, last) : (group.Last, group.Last);
    }

    /// <summary>
    /// Words as openai-whisper forms them: a unit starting with a space, or any unit of a script written without spaces
    /// (Chinese, Japanese, Thai...), starts a word; a change between such a script and another one starts a word; other
    /// units continue the word (English sub-words). A mark between two letters or digits with no space around it stays
    /// inside the word (3.5, U.S). Space-only units lead the next word. A word of punctuation only then joins a
    /// neighbour: an opening mark (or a quote after a space) the next word, any other mark the previous word.
    /// The units of all words together are exactly the segment's units, in order.
    /// </summary>
    internal static List<(int First, int Last)> Group(IReadOnlyList<WhisperTokenUnit> units)
    {
        var words = new List<(int First, int Last)>(); int? leading = null; bool infixBefore = false;
        for (int index = 0; index < units.Count; index++)
        {
            string text = units[index].Text;
            if (text.Trim().Length == 0) { leading ??= index; infixBefore = false; continue; }
            bool infix = words.Count > 0 && leading is null && IsPunctuationOnly(text) && !char.IsWhiteSpace(text[0]) && !char.IsWhiteSpace(text[^1]) &&
                EndsWithWordCharacter(units[index - 1].Text) && index + 1 < units.Count && StartsWithWordCharacter(units[index + 1].Text);
            bool starts = !infix && !infixBefore && (words.Count == 0 || leading is not null || char.IsWhiteSpace(text[0]) || IsPunctuationOnly(text) ||
                IsUnitScript(FirstRune(text)) || IsUnitScript(LastRune(units[words[^1].Last].Text)) ||
                IsPunctuationOnly(units[words[^1].Last].Text) && words[^1].First == words[^1].Last && !IsOpening(units[words[^1].Last].Text));
            if (starts) { words.Add((leading ?? index, index)); leading = null; }
            else words[^1] = (words[^1].First, index);
            infixBefore = infix;
        }
        if (leading is not null && words.Count > 0) words[^1] = (words[^1].First, units.Count - 1);
        string Text((int First, int Last) word) => string.Concat(Enumerable.Range(word.First, word.Last - word.First + 1).Select(i => units[i].Text));
        for (int index = words.Count - 2; index >= 0; index--)
        {
            string text = Text(words[index]);
            if (IsPunctuationOnly(text) && IsOpening(text)) { words[index + 1] = (words[index].First, words[index + 1].Last); words.RemoveAt(index); }
        }
        for (int index = 1; index < words.Count; index++)
        {
            string text = Text(words[index]);
            if (IsPunctuationOnly(text) && !IsOpening(text)) { words[index - 1] = (words[index - 1].First, words[index].Last); words.RemoveAt(index); index--; }
        }
        if (words.Count > 1 && IsPunctuationOnly(Text(words[0]))) { words[1] = (words[0].First, words[1].Last); words.RemoveAt(0); }
        return words;
    }

    internal static bool IsLexical(string text)
    {
        foreach (char c in text) if (!char.IsWhiteSpace(c) && !IsMark(c)) return true;
        return false;
    }

    internal static bool IsPunctuationOnly(string text)
    {
        bool any = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (!IsMark(c)) return false;
            any = true;
        }
        return any;
    }

    // Punctuation, plus the ASCII symbols openai-whisper also treats as punctuation.
    private static bool IsMark(char c) => char.IsPunctuation(c) || c is '$' or '+' or '<' or '=' or '>' or '^' or '`' or '|' or '~';

    private static bool IsOpening(string text)
    {
        string trimmed = text.TrimStart(); bool spaced = trimmed.Length < text.Length;
        foreach (char c in trimmed.TrimEnd())
        {
            if (c is '"' or '\'') { if (spaced) continue; return false; }
            if (c is '¿' or '¡' or '-') continue;
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is not (UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation)) return false;
        }
        return true;
    }

    // A letter or digit of a script written with spaces, right at the unit's edge.
    private static bool StartsWithWordCharacter(string text) => text.Length > 0 && char.IsLetterOrDigit(text[0]) && !IsUnitScript(FirstRune(text));

    private static bool EndsWithWordCharacter(string text) => text.Length > 0 && char.IsLetterOrDigit(text[^1]) && !IsUnitScript(LastRune(text));

    private static Rune FirstRune(string text)
    {
        foreach (Rune rune in text.EnumerateRunes()) if (!Rune.IsWhiteSpace(rune)) return rune;
        return new(' ');
    }

    private static Rune LastRune(string text)
    {
        string trimmed = text.TrimEnd();
        return trimmed.Length > 0 && Rune.DecodeLastFromUtf16(trimmed, out var rune, out _) == System.Buffers.OperationStatus.Done ? rune : new(' ');
    }

    /// <summary>Scripts written without spaces, where every Whisper unit is a word.</summary>
    internal static bool IsUnitScript(Rune rune) => rune.Value switch
    {
        >= 0x0e00 and <= 0x0eff => true,   // Thai, Lao
        >= 0x1000 and <= 0x109f => true,   // Myanmar
        >= 0x1780 and <= 0x17ff => true,   // Khmer
        >= 0x3040 and <= 0x30ff => true,   // Hiragana, Katakana
        >= 0x3100 and <= 0x312f => true,   // Bopomofo
        >= 0x31f0 and <= 0x31ff => true,   // Katakana extensions
        >= 0x3400 and <= 0x4dbf => true,   // CJK extension A
        >= 0x4e00 and <= 0x9fff => true,   // CJK unified ideographs
        >= 0xf900 and <= 0xfaff => true,   // CJK compatibility ideographs
        >= 0xff66 and <= 0xff9f => true,   // halfwidth Katakana
        >= 0x20000 and <= 0x3ffff => true, // CJK extensions B and later
        _ => false
    };
}

/// <summary>
/// The word-level JSON of one recognition run (M3.3), in openai-whisper's word-timestamp layout: segments[] with
/// id/start/end/text and words[] with word/start/end/probability, in seconds of the full meeting timeline, plus a
/// "projectecho" block that says where the times come from. It always describes the original recognition, never an
/// edited subtitle, and has every segment of it: a segment without checked word times has an empty words[] and keeps
/// its raw start/end only when they are an interval inside the audio (the final one may end up to 250 ms late and is
/// cut to the audio end, as its subtitle is); otherwise start and end are null, like an untimed subtitle.
/// </summary>
internal static class WhisperWordDocument
{
    internal const string Format = "projectecho-whisper-words-1";
    internal const int MaximumBytes = 64 * 1024 * 1024;

    internal sealed record Metadata(string MeetingId, string RevisionId, string? Attempt, string? Model, string? ConfiguredLanguage, string? DtwPreset,
        bool RebuiltLater);

    /// <summary>The raw times of a segment without words, when they can be replayed; null otherwise.</summary>
    internal static (long Start, long End)? RawInterval(WhisperTimedSegment segment, bool final, long durationMs)
    {
        long from = segment.Raw.FromMs, to = segment.Raw.ToMs;
        if (from < 0 || to <= from || from >= durationMs) return null;
        if (to <= durationMs) return (from, to);
        return final && to - durationMs <= WhisperTimestampBoundary.MaximumOverrunMs ? (from, durationMs) : null;
    }

    internal static int SegmentsWithoutTimes(WhisperWordTimeline timeline) =>
        timeline.Segments.Where((segment, index) => segment.Words is not { Count: > 0 } &&
            RawInterval(segment, index == timeline.Segments.Count - 1, timeline.DurationMs) is null).Count();

    internal static byte[] Write(WhisperWordTimeline timeline, Metadata metadata)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("text", string.Concat(timeline.Segments.Select(segment => segment.Raw.Text)));
            writer.WriteStartArray("segments");
            for (int id = 0; id < timeline.Segments.Count; id++)
            {
                var segment = timeline.Segments[id];
                var words = segment.Words ?? [];
                writer.WriteStartObject();
                writer.WriteNumber("id", id);
                var interval = words.Count > 0 ? (words[0].StartMs, words[^1].EndMs) : RawInterval(segment, id == timeline.Segments.Count - 1, timeline.DurationMs);
                if (interval is { } times) { writer.WriteNumber("start", Seconds(times.Item1)); writer.WriteNumber("end", Seconds(times.Item2)); }
                else { writer.WriteNull("start"); writer.WriteNull("end"); }
                writer.WriteString("text", segment.Raw.Text);
                writer.WriteStartArray("words");
                foreach (var word in words)
                {
                    writer.WriteStartObject();
                    writer.WriteString("word", word.Text);
                    writer.WriteNumber("start", Seconds(word.StartMs));
                    writer.WriteNumber("end", Seconds(word.EndMs));
                    if (word.Probability is double probability and >= 0 and <= 1) writer.WriteNumber("probability", Math.Round((decimal)probability, 4));
                    else writer.WriteNull("probability");
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            string? language = timeline.Json.Language ?? (metadata.ConfiguredLanguage is "auto" ? null : metadata.ConfiguredLanguage);
            if (language is null) writer.WriteNull("language"); else writer.WriteString("language", language);
            writer.WriteStartObject("projectecho");
            writer.WriteString("format", Format);
            writer.WriteString("source", "original-recognition");
            writer.WriteString("meetingId", metadata.MeetingId);
            writer.WriteString("revisionId", metadata.RevisionId);
            if (metadata.Attempt is null) writer.WriteNull("attempt"); else writer.WriteString("attempt", metadata.Attempt);
            if (metadata.Model is null) writer.WriteNull("model"); else writer.WriteString("model", metadata.Model);
            writer.WriteString("timeSource", timeline.TimeSource);
            if (metadata.DtwPreset is null) writer.WriteNull("dtwPreset"); else writer.WriteString("dtwPreset", metadata.DtwPreset);
            writer.WriteBoolean("speechOnsetFromAudio", timeline.OnsetFromAudio);
            writer.WriteBoolean("rebuiltWithoutAudio", metadata.RebuiltLater);
            writer.WriteString("timeline", "full-meeting-seconds");
            writer.WriteString("timestampQuality", "approximate");
            writer.WriteNumber("words", timeline.WordCount);
            writer.WriteNumber("wordsStartingAtSpeechOnset", timeline.WordsWithOnset);
            writer.WriteNumber("segmentsWithoutDtw", timeline.SegmentsWithoutDtw);
            writer.WriteNumber("segmentsWithoutWords", timeline.SegmentsWithoutWords);
            writer.WriteNumber("segmentsWithoutTimes", SegmentsWithoutTimes(timeline));
            writer.WriteString("policy", WhisperWordTimeline.Policy);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        if (stream.Length > MaximumBytes) throw new InvalidDataException("词级时间 JSON 超过 64 MiB。");
        return stream.ToArray();
    }

    private static decimal Seconds(long milliseconds) => milliseconds / 1000m;
}

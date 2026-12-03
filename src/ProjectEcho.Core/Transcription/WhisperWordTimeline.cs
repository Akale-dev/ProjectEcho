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

/// <summary>A raw segment with its words; <see cref="Words"/> is null when its tokens could not be read.</summary>
internal sealed record WhisperTimedSegment(WhisperJsonSegment Raw, IReadOnlyList<WhisperWord>? Words, bool Dtw);

/// <summary>
/// Word times of one recognition run, shared by subtitle splitting and the word-level JSON (M3.3).
/// With DTW, a token's DTW time is about where that token ends: a word ends at the DTW time of its last token (trailing
/// punctuation does not extend it) and starts where the word before it ended; the first word of a segment starts no
/// earlier than the segment. Without DTW the raw token offsets are used. Either way a start then moves later to the
/// sound after a clear silence when the recognition audio was available (<see cref="SpeechEnergy"/>). Nothing is
/// derived from text length, and words never overlap or go back in time.
/// </summary>
internal sealed class WhisperWordTimeline
{
    internal const string Policy = "m3.3-words-dtw-end-start-after-previous-word-audio-onset-v1";

    private WhisperWordTimeline(WhisperJsonResult json, IReadOnlyList<WhisperTimedSegment> segments, bool dtwRequested, bool onsetFromAudio)
    {
        Json = json; Segments = segments; DtwRequested = dtwRequested; OnsetFromAudio = onsetFromAudio;
    }

    public WhisperJsonResult Json { get; }
    public IReadOnlyList<WhisperTimedSegment> Segments { get; }
    public bool DtwRequested { get; }
    public bool OnsetFromAudio { get; }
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

    internal static WhisperWordTimeline Build(WhisperJsonResult json, bool useDtw, SpeechEnergy? energy, long durationMs, CancellationToken token)
    {
        var segments = new List<WhisperTimedSegment>(json.Segments.Count);
        long previousEnd = 0;
        foreach (var raw in json.Segments)
        {
            token.ThrowIfCancellationRequested();
            if (raw.Units is not { Count: > 0 } units) { segments.Add(new(raw, null, false)); continue; }
            var groups = Group(units);
            bool dtw = useDtw && groups.Count > 0 && groups.All(group => units[Core(units, group).Last].DtwMs is not null);
            var words = new List<WhisperWord>(groups.Count);
            for (int index = 0; index < groups.Count; index++)
            {
                var (first, last) = groups[index];
                var (coreFirst, coreLast) = Core(units, groups[index]);
                long end = dtw ? units[coreLast].DtwMs!.Value : units[coreLast].ToMs;
                end = Math.Max(Math.Clamp(end, 0, durationMs), previousEnd);
                long punctuationEnd = coreLast == last ? end :
                    Math.Clamp(dtw ? units[last].DtwMs ?? end : units[last].ToMs, end, Math.Max(end, durationMs));
                long windowStart = dtw
                    ? index == 0 && raw.FromMs < end ? Math.Max(previousEnd, raw.FromMs) : previousEnd
                    : Math.Max(previousEnd, units[coreFirst].FromMs);
                windowStart = Math.Clamp(windowStart, 0, end);
                long start = windowStart; bool onset = false;
                if (energy?.FindOnset(windowStart, end) is long sound)
                {
                    long moved = Math.Max(windowStart, sound - SpeechEnergy.PrerollMs);
                    if (moved > windowStart && moved < end) { start = moved; onset = true; }
                }
                double probabilitySum = 0; int probabilityCount = 0;
                for (int unit = coreFirst; unit <= coreLast; unit++) { probabilitySum += units[unit].ProbabilitySum; probabilityCount += units[unit].ProbabilityCount; }
                var text = new StringBuilder();
                for (int unit = first; unit <= last; unit++) text.Append(units[unit].Text);
                words.Add(new(text.ToString(), first, last, coreFirst, coreLast, start, end, punctuationEnd,
                    probabilityCount == 0 ? null : probabilitySum / probabilityCount, onset));
                previousEnd = end;
            }
            segments.Add(new(raw, words, dtw));
        }
        return new(json, segments, useDtw, energy is not null);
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
/// edited subtitle.
/// </summary>
internal static class WhisperWordDocument
{
    internal const string Format = "projectecho-whisper-words-1";
    internal const int MaximumBytes = 64 * 1024 * 1024;

    internal sealed record Metadata(string MeetingId, string RevisionId, string? Attempt, string? Model, string? ConfiguredLanguage, string? DtwPreset,
        bool RebuiltLater);

    internal static byte[] Write(WhisperWordTimeline timeline, Metadata metadata)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("text", string.Concat(timeline.Segments.Select(segment => segment.Raw.Text)));
            writer.WriteStartArray("segments");
            int id = 0;
            foreach (var segment in timeline.Segments)
            {
                var words = segment.Words ?? [];
                writer.WriteStartObject();
                writer.WriteNumber("id", id++);
                writer.WriteNumber("start", Seconds(words.Count > 0 ? words[0].StartMs : segment.Raw.FromMs));
                writer.WriteNumber("end", Seconds(words.Count > 0 ? words[^1].EndMs : segment.Raw.ToMs));
                writer.WriteString("text", segment.Raw.Text);
                writer.WriteStartArray("words");
                foreach (var word in words)
                {
                    writer.WriteStartObject();
                    writer.WriteString("word", word.Text);
                    writer.WriteNumber("start", Seconds(word.StartMs));
                    writer.WriteNumber("end", Seconds(word.EndMs));
                    if (word.Probability is double probability) writer.WriteNumber("probability", Math.Round((decimal)probability, 4));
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
            writer.WriteString("policy", WhisperWordTimeline.Policy);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        if (stream.Length > MaximumBytes) throw new InvalidDataException("词级时间 JSON 超过 64 MiB。");
        return stream.ToArray();
    }

    private static decimal Seconds(long milliseconds) => milliseconds / 1000m;
}

using System.Text;
using System.Text.Json;

namespace ProjectEcho.Core.Transcription;

/// <summary>
/// Sentence punctuation is a text heuristic; times are only copied from matching raw Whisper tokens or, from M3.3, from
/// the recognition run's word times (DTW and the audio onset). Missing, conflicting or unusable timing leaves the
/// original cue intact. Never interpolate by text length.
/// </summary>
internal static class WhisperSentenceSegmenter
{
    internal const string Policy = "sentence-punctuation-preferred-phrase-boundaries-v2";
    /// <summary>M3.3: splits between words at their word times; a cue start moves later to the speech onset, its end keeps the rule.</summary>
    internal const string WordTimePolicy = "m3.3-word-time-splits-onset-starts-v1";
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
        { "Mr", "Mrs", "Ms", "Dr", "Prof", "Sr", "Jr", "St", "vs", "etc", "e.g", "i.e" };

    internal static List<TranscriptSegment> Normalize(List<TranscriptSegment> original, string jsonPath,
        long durationMs, List<string> warnings, CancellationToken token, WhisperWordTimeline? timeline = null)
    {
        var fallbackWarnings = new List<string>();
        var fallback = WhisperZeroDurationTimestamp.WithoutUnsupportedTimes(original, durationMs, fallbackWarnings);
        // Validate before JSON processing or joining. Negative/reversed/out-of-range zero cues,
        // invalid text/identity and absolute hard-limit violations remain fatal.
        TranscriptFiles.ValidateSegments(fallback, TranscriptFiles.MaximumDurationMs);
        // Prepare every raw out-of-range cue for absent/corrupt JSON without changing the raw
        // list used for complete JSON/SRT correspondence. No neighbor or whole-file shift is used.
        var fallbackOverrunWarnings = new List<string>(); int overrunCount = 0;
        for (int index = 0; index < original.Count; index++)
        {
            if (!WhisperOverrunTimestamp.RequiresNormalization(original[index], index, original.Count, durationMs)) continue;
            fallback[index] = WhisperOverrunTimestamp.Untimed(original[index]); overrunCount++;
            WhisperOverrunTimestamp.AddDiagnostic(fallbackOverrunWarnings, WhisperOverrunTimestamp.Diagnostic(original[index], durationMs));
        }
        WhisperOverrunTimestamp.AddDiagnosticSummary(fallbackOverrunWarnings, overrunCount);
        fallbackWarnings.AddRange(fallbackOverrunWarnings);
        // JSON full includes a large amount of per-token metadata; keep a separate, bounded local limit.
        try
        {
            var json = timeline?.Json ?? WhisperTokenJson.Parse(TranscriptFiles.ReadBounded(jsonPath, token, WhisperTokenJson.MaximumBytes), token);
            if (json.Segments.Count != original.Count) throw new InvalidDataException("JSON/SRT 段数量不一致。");
            // Match the complete output before trusting any per-token time; a late mismatch must
            // not leave earlier recovered timestamps or their warnings in a partial result.
            for (int index = 0; index < original.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var entry = json.Segments[index]; TranscriptSegment source = original[index];
                if (entry.Text.Trim() != source.Text || entry.FromMs != source.StartMs || entry.ToMs != source.EndMs)
                    throw new InvalidDataException("JSON/SRT 文字或时间不一致。");
            }
            var recoveryWarnings = new List<string>(); int zeroCount = 0;
            var overrunWarnings = new List<string>();
            var result = new List<WhisperPhraseFragment>(); int splitCount = 0, unchangedCount = 0, wordTimedCount = 0;
            for (int index = 0; index < original.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                TranscriptSegment source = original[index]; var entry = json.Segments[index];
                string text = entry.Text; bool recoveredTimes = false;
                if (WhisperOverrunTimestamp.RequiresNormalization(source, index, original.Count, durationMs))
                {
                    if (WhisperOverrunTimestamp.TryRecover(source, text, entry.Units, durationMs, out var recovered))
                    {
                        WhisperOverrunTimestamp.AddDiagnostic(overrunWarnings, WhisperOverrunTimestamp.Diagnostic(source, durationMs, recovered));
                        source = recovered; recoveredTimes = true;
                    }
                    else
                    {
                        result.Add(new(fallback[index]));
                        WhisperOverrunTimestamp.AddDiagnostic(overrunWarnings, WhisperOverrunTimestamp.Diagnostic(source, durationMs));
                        continue;
                    }
                }
                else if (WhisperZeroDurationTimestamp.IsEligible(source, durationMs))
                {
                    zeroCount++;
                    if (WhisperZeroDurationTimestamp.TryRecover(source, text, entry.Units, durationMs, out var recovered))
                    {
                        WhisperZeroDurationTimestamp.AddDiagnostic(recoveryWarnings, $"Whisper 零时长片段 {source.SegmentId}：原始 {source.StartMs}–{source.EndMs} ms；" +
                            $"按本段全文匹配且单调有效的原始 token 时间恢复为 {recovered.StartMs}–{recovered.EndMs} ms，仍为 approximate，需人工校对。");
                        source = recovered; recoveredTimes = true;
                    }
                    else
                    {
                        result.Add(new(fallback[index]));
                        WhisperZeroDurationTimestamp.AddDiagnostic(recoveryWarnings, $"Whisper 零时长片段 {source.SegmentId}：原始 {source.StartMs}–{source.EndMs} ms；没有可核对的有效词时间，" +
                            "全部文字与顺序保留，标为无时间待校对；未猜测回听区间。");
                        continue;
                    }
                }
                // Word times replace the token rule where they add something: DTW, or a start the audio moved. Cues whose own
                // times had to be recovered keep the token rule they were recovered with.
                List<WhisperPhraseFragment>? cues = null;
                if (!recoveredTimes && timeline?.Segments[index] is { Words: { Count: > 0 } words } timed &&
                    (timed.Dtw || words.Any(word => word.StartFromOnset)) && entry.Units is { } timedUnits)
                {
                    cues = SplitByWords(source, text, timedUnits, words);
                    if (cues is not null) wordTimedCount++;
                }
                cues ??= SplitByTokens(source, text, entry.Units);
                // Preserve the old small final-cue clipping policy, but do not let splitting
                // create earlier out-of-range subcues or a final subcue beginning beyond EOF.
                if (WhisperOverrunTimestamp.IsLegacyFinalCue(source, index, original.Count, durationMs) &&
                    (cues.Take(cues.Count - 1).Any(cue => cue.Cue.EndMs > durationMs) || cues[^1].Cue.StartMs >= durationMs))
                    cues = [new(source)];
                result.AddRange(cues);
                if (cues.Count > 1) splitCount += cues.Count(cue => cue.Boundary == WhisperPhraseBoundary.Sentence);
                else if (SentenceEnds(text).Any(position => position < text.TrimEnd().Length)) unchangedCount++;
            }
            // A length limit is a display guard, not a sentence boundary. Prefer an already
            // emitted clause mark or a verified token gap at a word boundary before the guard.
            var merged = WhisperPhraseReflow.Merge(result, EndsSentence, token, out int merges, out int preferredCuts);
            if (merged.Count > TranscriptFiles.MaximumSegments) throw new InvalidDataException("分句后超过五万段。");
            for (int i = 0; i < merged.Count; i++) merged[i] = merged[i] with { SegmentId = $"segment-{i + 1:D6}" };
            WhisperZeroDurationTimestamp.AddDiagnosticSummary(recoveryWarnings, zeroCount);
            WhisperOverrunTimestamp.AddDiagnosticSummary(overrunWarnings, overrunCount);
            warnings.AddRange(recoveryWarnings);
            warnings.AddRange(overrunWarnings);
            if (timeline is null || wordTimedCount == 0)
                warnings.Add($"字幕按句末标点分句（拆分 {splitCount} 处、合并相邻未完句 {merges} 处）；边界只取模型 token/原段时间，仍为 approximate，不是强制对齐。");
            else
            {
                string times = timeline.TimeSource is "dtw" or "mixed" ? "DTW 词级时间" : "模型 token 时间";
                warnings.Add($"字幕按句末标点分句（拆分 {splitCount} 处、合并相邻未完句 {merges} 处）；拆分处取{times}，仍为 approximate，不是强制对齐。");
                var onsetStarts = timeline.Segments.Where(segment => segment.Words is not null).SelectMany(segment => segment.Words!)
                    .Where(word => word.StartFromOnset).Select(word => word.StartMs).ToHashSet();
                int moved = merged.Count(cue => cue.StartMs is long start && onsetStarts.Contains(start));
                if (moved > 0) warnings.Add($"{moved} 条字幕的开始时间按识别音频的音量移到开口处（保留约 0.1 秒提前量）；结束时间按原规则。");
                if (timeline.SegmentsWithoutDtw > 0) warnings.Add($"{timeline.SegmentsWithoutDtw} 个原段没有 DTW 时间，按模型 token 时间分句。");
            }
            if (preferredCuts > 0) warnings.Add($"{preferredCuts} 处长度保护边界优先采用原有分句标点或词间 token 停顿；未补写标点，也不保证是语义句末。");
            if (unchangedCount > 0) warnings.Add($"{unchangedCount} 个原段含句末标点但没有可用的 token 分句边界，保留原段时间，未按字数猜测。");
            return merged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or DecoderFallbackException)
        {
            warnings.Add("未取得可核对的完整 token 时间，保留模型原段；未按字数推算句子时间。可重新转写生成独立版本。");
            warnings.AddRange(fallbackWarnings);
            return fallback;
        }
    }

    // The rule before M3.3, on the raw token offsets: a cue ends where its last token ends, the next starts where the next token starts.
    private static List<WhisperPhraseFragment> SplitByTokens(TranscriptSegment source, string text, IReadOnlyList<WhisperTokenUnit>? units)
    {
        if (units is null) return [new(source)];
        long lastEnd = source.StartMs!.Value;
        foreach (var unit in units)
            if (unit.FromMs < lastEnd || unit.ToMs < unit.FromMs || unit.ToMs > source.EndMs) return [new(source)];
            else lastEnd = unit.ToMs;
        if (!Joins(units, text)) return [new(source)];
        var sentenceEnds = SentenceEnds(text).ToHashSet();
        int trimmedLength = text.TrimEnd().Length;
        var result = new List<WhisperPhraseFragment>(); int startCharacter = 0; long startTime = source.StartMs.Value;
        for (int unitIndex = 0; unitIndex < units.Count - 1; unitIndex++)
        {
            int endCharacter = units[unitIndex].End;
            if (endCharacter >= trimmedLength) break;
            long endTime = units[unitIndex].ToMs, nextTime = units[unitIndex + 1].FromMs;
            if (endTime <= startTime || nextTime < endTime || nextTime >= source.EndMs) continue;
            if (!Cut(source, text, sentenceEnds, ref startCharacter, ref startTime, endCharacter, endTime, nextTime, result)) continue;
        }
        return Finish(source, text, startCharacter, startTime, result);
    }

    /// <summary>
    /// M3.3: candidate boundaries lie between words. A cue ends where its last word ends, or later up to the time of the
    /// punctuation after it but never past the next word's start; the next cue starts at that word's start. The first
    /// cue starts at its first word's start when that is later than the raw cue start (the speech onset). The last cue
    /// keeps the raw end. Null when the units do not spell the segment text.
    /// </summary>
    private static List<WhisperPhraseFragment>? SplitByWords(TranscriptSegment source, string text, IReadOnlyList<WhisperTokenUnit> units,
        IReadOnlyList<WhisperWord> words)
    {
        if (!Joins(units, text) || words[^1].Last != units.Count - 1 || source.StartMs is not long rawStart || source.EndMs is not long rawEnd)
            return null;
        var sentenceEnds = SentenceEnds(text).ToHashSet();
        int trimmedLength = text.TrimEnd().Length;
        long firstStart = words[0].StartMs > rawStart && words[0].StartMs < rawEnd ? words[0].StartMs : rawStart;
        var result = new List<WhisperPhraseFragment>(); int startCharacter = 0; long startTime = firstStart;
        for (int wordIndex = 0; wordIndex < words.Count - 1; wordIndex++)
        {
            var word = words[wordIndex];
            int endCharacter = units[word.Last].End;
            if (endCharacter >= trimmedLength) break;
            long nextTime = words[wordIndex + 1].StartMs;
            long endTime = Math.Max(word.EndMs, Math.Min(word.PunctuationEndMs, nextTime));
            if (endTime <= startTime || nextTime < endTime || nextTime >= rawEnd) continue;
            Cut(source, text, sentenceEnds, ref startCharacter, ref startTime, endCharacter, endTime, nextTime, result);
        }
        return Finish(source, text, startCharacter, startTime, result);
    }

    private static bool Cut(TranscriptSegment source, string text, HashSet<int> sentenceEnds, ref int startCharacter, ref long startTime,
        int endCharacter, long endTime, long nextTime, List<WhisperPhraseFragment> result)
    {
        var boundary = sentenceEnds.Contains(endCharacter) ? WhisperPhraseBoundary.Sentence :
            WhisperPhraseReflow.PreferredBoundary(text, endCharacter, nextTime - endTime);
        if (boundary == WhisperPhraseBoundary.Raw) return false;
        string sentence = text[startCharacter..endCharacter].Trim();
        if (sentence.Length == 0) return false;
        result.Add(new(source with { StartMs = startTime, EndMs = endTime, Text = sentence }, boundary,
            SeparatorBefore(text, startCharacter)));
        startCharacter = endCharacter; startTime = nextTime;
        return true;
    }

    private static List<WhisperPhraseFragment> Finish(TranscriptSegment source, string text, int startCharacter, long startTime,
        List<WhisperPhraseFragment> result)
    {
        string tail = text[startCharacter..].Trim();
        if (tail.Length > 0) result.Add(new(source with { StartMs = startTime, Text = tail },
            SeparatorBefore: SeparatorBefore(text, startCharacter)));
        return result.Count == 0 ? [new(source)] : result;
    }

    private static bool Joins(IReadOnlyList<WhisperTokenUnit> units, string text)
    {
        if (units.Count == 0 || units[^1].End != text.Length) return false;
        int position = 0;
        foreach (var unit in units)
        {
            if (string.CompareOrdinal(text, position, unit.Text, 0, unit.Text.Length) != 0) return false;
            position += unit.Text.Length;
        }
        return position == text.Length;
    }

    private static string? SeparatorBefore(string text, int position)
    {
        if (position == 0) return null;
        int end = position;
        while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
        return text[position..end];
    }

    private static bool EndsSentence(string text) => SentenceEnds(text).LastOrDefault() == text.TrimEnd().Length;

    private static IEnumerable<int> SentenceEnds(string text)
    {
        for (int index = 0; index < text.Length; index++)
        {
            char c = text[index];
            if (c is not ('。' or '！' or '？' or '!' or '?' or '.')) continue;
            if (c == '.')
            {
                // Decimal/version/URL dots and common titles/initials are not reliable sentence ends.
                if (index + 1 < text.Length && char.IsLetterOrDigit(text[index + 1])) continue;
                int wordStart = index;
                while (wordStart > 0 && (char.IsLetter(text[wordStart - 1]) || text[wordStart - 1] == '.')) wordStart--;
                string word = text[wordStart..index];
                if (Abbreviations.Contains(word) || word.Length == 1 && char.IsLetter(word[0]) || word.Contains('.')) continue;
            }
            while (index + 1 < text.Length && (text[index + 1] is '。' or '！' or '？' or '!' or '?' or '.' or
                '"' or '\'' or '”' or '’' or '」' or '』' or '》' or ')' or '）' or ']' or '】')) index++;
            yield return index + 1;
        }
    }
}

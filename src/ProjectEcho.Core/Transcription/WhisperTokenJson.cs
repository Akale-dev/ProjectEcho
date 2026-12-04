using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace ProjectEcho.Core.Transcription;

/// <summary>The raw times of one token, in milliseconds; <see cref="DtwMs"/> when whisper-cli computed one.</summary>
internal readonly record struct WhisperTokenSpan(long FromMs, long ToMs, long? DtwMs);

/// <summary>
/// One lexical unit of a Whisper segment (M3.3): a text token, or the few consecutive tokens that only together spell
/// whole characters (whisper.cpp splits a rare character into byte tokens). <see cref="End"/> is the character position
/// right after this unit in the segment's token text. Times are milliseconds: the first token's start, the last token's
/// end and the last token's DTW time. <see cref="Parts"/> keeps every joined token's own times, so a rule that checks
/// token times checks each of them, not only the outer ones. <see cref="ProbabilityCount"/> counts the tokens that had a
/// valid probability (0 to 1); <see cref="ProbabilitySum"/> is their sum.
/// </summary>
internal sealed record WhisperTokenUnit(string Text, int End, long FromMs, long ToMs, long? DtwMs,
    double ProbabilitySum, int ProbabilityCount, IReadOnlyList<WhisperTokenSpan>? Parts = null)
{
    /// <summary>The times of each token of this unit (one entry for an ordinary token).</summary>
    public IReadOnlyList<WhisperTokenSpan> Spans => Parts ?? [new(FromMs, ToMs, DtwMs)];
}

/// <summary>A raw Whisper segment; <see cref="Units"/> is null when its tokens are missing or malformed.</summary>
internal sealed record WhisperJsonSegment(string Text, long FromMs, long ToMs, IReadOnlyList<WhisperTokenUnit>? Units);

/// <summary><see cref="HasTokens"/> is false for output without token lists (whisper-cli -oj, used before M3B).</summary>
internal sealed record WhisperJsonResult(bool Multilingual, string? Language, IReadOnlyList<WhisperJsonSegment> Segments, bool HasTokens = true)
{
    public bool HasDtw => Segments.Any(segment => segment.Units?.Any(unit => unit.DtwMs is not null) == true);
}

/// <summary>
/// Reads whisper-cli's full JSON (-ojf) from its bytes. Token text is taken as raw UTF-8, so a character whisper.cpp
/// split across tokens is joined again instead of making the whole file unreadable; everything else is validated as
/// strictly as before. Control tokens (id at or above end-of-text) are not text. A token not as whisper-cli writes it (a
/// field missing, null or of another type) leaves only its own segment without units; the file, its segments with their
/// text and times, must be whole.
/// </summary>
internal static class WhisperTokenJson
{
    internal const int MaximumBytes = 64 * 1024 * 1024;
    // A UTF-8 character has at most four bytes; a longer run of fragments is not a split character.
    private const int MaximumTokensPerUnit = 8;

    internal static WhisperJsonResult Parse(byte[] bytes, CancellationToken token)
    {
        ReadOnlyMemory<byte> json = bytes;
        if (json.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) json = json[3..];
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        TranscriptFiles.CheckDuplicates(document.RootElement);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Whisper JSON 不是对象。");
        bool multilingual = root.GetProperty("model").GetProperty("multilingual").GetBoolean();
        string? language = root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("language", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (language is not null && (language.Length is < 2 or > 16 || language.Any(c => c is not (>= 'a' and <= 'z') and not '-'))) language = null;
        var entries = root.GetProperty("transcription");
        if (entries.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Whisper JSON 缺少分段数组。");
        if (entries.GetArrayLength() > TranscriptFiles.MaximumSegments) throw new InvalidDataException("Whisper JSON 超过五万段。");
        int endOfText = multilingual ? 50257 : 50256;
        var segments = new List<WhisperJsonSegment>(entries.GetArrayLength()); bool tokenLists = false;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (entry.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Whisper JSON 分段无效。");
            string text = entry.GetProperty("text").GetString() ?? throw new InvalidDataException("Whisper JSON 分段缺少文字。");
            if (!TryOffsets(entry, out long from, out long to)) throw new InvalidDataException("Whisper JSON 分段缺少时间。");
            tokenLists |= entry.TryGetProperty("tokens", out var list) && list.ValueKind == JsonValueKind.Array;
            segments.Add(new(text, from, to, Units(entry, endOfText)));
        }
        return new(multilingual, language, segments, tokenLists);
    }

    /// <summary>True when the units spell exactly the segment text, in order.</summary>
    internal static bool Spells(IReadOnlyList<WhisperTokenUnit> units, string text)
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

    private static List<WhisperTokenUnit>? Units(JsonElement entry, int endOfText)
    {
        if (!entry.TryGetProperty("tokens", out var array) || array.ValueKind != JsonValueKind.Array) return null;
        var units = new List<WhisperTokenUnit>();
        var pending = new List<byte>(); var spans = new List<WhisperTokenSpan>(); int pendingTokens = 0, end = 0, probabilityCount = 0;
        long from = 0, to = 0; long? dtw = null; double probabilitySum = 0;
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt32(out int tokenId) || tokenId < 0) return null;
            if (tokenId >= endOfText)
            {
                // A control token inside a split character: the bytes around it cannot be joined.
                if (pendingTokens > 0) return null;
                continue;
            }
            if (!item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
                !TryOffsets(item, out long tokenFrom, out long tokenTo)) return null;
            if (pendingTokens == 0) from = tokenFrom;
            pending.AddRange(Unescape(JsonMarshal.GetRawUtf8Value(text)[1..^1]));
            to = tokenTo; pendingTokens++;
            dtw = item.TryGetProperty("t_dtw", out var time) && time.ValueKind == JsonValueKind.Number &&
                time.TryGetInt64(out long centiseconds) && centiseconds is >= 0 and < long.MaxValue / 10 ? centiseconds * 10 : null;
            spans.Add(new(tokenFrom, tokenTo, dtw));
            // Only a probability (0 to 1) counts; any other number is treated as missing.
            if (item.TryGetProperty("p", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double probability) &&
                probability is >= 0 and <= 1) { probabilitySum += probability; probabilityCount++; }
            switch (Completeness(CollectionsMarshal.AsSpan(pending)))
            {
                case Utf8State.Incomplete:
                    if (pendingTokens >= MaximumTokensPerUnit) return null;
                    continue;
                case Utf8State.Invalid: return null;
            }
            string unit = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(pending));
            end += unit.Length;
            if (end > TranscriptFiles.MaximumSegmentCharacters) return null;
            units.Add(new(unit, end, from, to, dtw, probabilitySum, probabilityCount, spans.Count > 1 ? spans.ToArray() : null));
            pending.Clear(); spans.Clear(); pendingTokens = 0; probabilitySum = 0; probabilityCount = 0;
        }
        return pendingTokens > 0 ? null : units;
    }

    internal enum Utf8State { Complete, Incomplete, Invalid }

    /// <summary>Whole characters, a valid start of one more character still waiting for its bytes, or invalid bytes.</summary>
    internal static Utf8State Completeness(ReadOnlySpan<byte> bytes)
    {
        if (Utf8.IsValid(bytes)) return Utf8State.Complete;
        int lead = bytes.Length - 1;
        while (lead >= 0 && bytes.Length - lead <= 3 && (bytes[lead] & 0xc0) == 0x80) lead--;
        if (lead < 0) return Utf8State.Invalid;
        int length = bytes[lead] switch { >= 0xc2 and <= 0xdf => 2, >= 0xe0 and <= 0xef => 3, >= 0xf0 and <= 0xf4 => 4, _ => 0 };
        return length > bytes.Length - lead && Utf8.IsValid(bytes[..lead]) ? Utf8State.Incomplete : Utf8State.Invalid;
    }

    /// <summary>The bytes of a JSON string's content (without quotes), with its escapes resolved; lone surrogates become U+FFFD.</summary>
    internal static byte[] Unescape(ReadOnlySpan<byte> raw)
    {
        if (raw.IndexOf((byte)'\\') < 0) return raw.ToArray();
        // No escape is shorter than what it stands for, so the result fits in the raw length.
        var buffer = new byte[raw.Length]; int count = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            byte b = raw[i];
            if (b != (byte)'\\') { buffer[count++] = b; continue; }
            if (++i >= raw.Length) throw new InvalidDataException("JSON 字符串转义不完整。");
            switch ((char)raw[i])
            {
                case '"': buffer[count++] = (byte)'"'; break;
                case '\\': buffer[count++] = (byte)'\\'; break;
                case '/': buffer[count++] = (byte)'/'; break;
                case 'b': buffer[count++] = 8; break;
                case 'f': buffer[count++] = 12; break;
                case 'n': buffer[count++] = 10; break;
                case 'r': buffer[count++] = 13; break;
                case 't': buffer[count++] = 9; break;
                case 'u':
                    int unit = Hex(raw, i + 1), scalar = unit; i += 4;
                    if (unit is >= 0xd800 and <= 0xdbff && i + 6 < raw.Length && raw[i + 1] == (byte)'\\' && raw[i + 2] == (byte)'u' &&
                        Hex(raw, i + 3) is int low and >= 0xdc00 and <= 0xdfff)
                    { scalar = char.ConvertToUtf32((char)unit, (char)low); i += 6; }
                    if (scalar is >= 0xd800 and <= 0xdfff) scalar = 0xfffd;
                    count += new Rune(scalar).EncodeToUtf8(buffer.AsSpan(count));
                    break;
                default: throw new InvalidDataException("JSON 字符串转义无效。");
            }
        }
        return buffer[..count];
    }

    private static int Hex(ReadOnlySpan<byte> raw, int index)
    {
        if (index + 4 > raw.Length) throw new InvalidDataException("JSON \\u 转义不完整。");
        int value = 0;
        for (int i = index; i < index + 4; i++)
        {
            int digit = raw[i] switch
            {
                >= (byte)'0' and <= (byte)'9' => raw[i] - '0',
                >= (byte)'a' and <= (byte)'f' => raw[i] - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => raw[i] - 'A' + 10,
                _ => throw new InvalidDataException("JSON \\u 转义无效。")
            };
            value = value * 16 + digit;
        }
        return value;
    }

    /// <summary>The whole-millisecond offsets of a segment or token; false, never an exception, when either is missing or no integer (null included).</summary>
    internal static bool TryOffsets(JsonElement value, out long from, out long to)
    {
        from = to = -1;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty("offsets", out var offsets) &&
            offsets.ValueKind == JsonValueKind.Object && offsets.TryGetProperty("from", out var a) && a.ValueKind == JsonValueKind.Number &&
            a.TryGetInt64(out from) && offsets.TryGetProperty("to", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out to);
    }
}

using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.Json;
using ProjectEcho.Core.Transcription;

/// <summary>M3.3 word-level time and speech-onset subtitle starts. Synthetic JSON, synthetic audio and the synthetic CLI fixture only.</summary>
internal static class M33WordTimeTests
{
    internal static void Register(Action<string, Action> run, string output)
    {
        string root = Path.Combine(output, "m33-word-times"); Directory.CreateDirectory(root);
        run("M3.3-SYNTH model header names the official DTW preset and nothing else", ModelPresets);
        run("M3.3-SYNTH whisper-cli help decides the DTW flags", HelpOptions);
        run("M3.3-SYNTH token JSON joins characters split into byte tokens and resolves escapes", ByteSplitTokens);
        run("M3.3-SYNTH a split character no longer drops sentence splitting for the whole file", () => ByteSplitSentences(root));
        run("M3.3-SYNTH words follow openai-whisper for English sub-words punctuation decimals and quotes", EnglishWords);
        run("M3.3-SYNTH Chinese words are Whisper units, mixed script splits at the script change", ChineseWords);
        run("M3.3-SYNTH DTW word times: end at the last token, start after the previous word, never backwards", DtwTimes);
        run("M3.3-SYNTH speech onset needs a clear silence, keeps 100 ms and never passes the word end", SpeechOnsets);
        run("M3.3-SYNTH word time switch defaults on for settings written before M3.3", () => SettingsDefault(root));
        run("M3.3-WINDOWS SYNTHETIC CLI DTW run trims subtitle starts, keeps words.json and exports the original recognition", () => EndToEnd(root, true));
        run("M3.3-WINDOWS SYNTHETIC CLI switch off: token times, no DTW flags, starts still follow the audio", () => EndToEnd(root, false));
        run("M3.3-WINDOWS SYNTHETIC CLI DTW splits a segment between sentences at word times", () => SentenceSplit(root));
        // Codex review docs/114.
        run("M3.3-REVIEW114 #1 word times follow the run's SRT: a mismatched token JSON gives none, a segment spelling other text keeps its text", () => ReviewSrtCheck(root));
        run("M3.3-REVIEW114 #2 a segment timed outside the audio gives no words and does not move later words", () => ReviewOutsideAudio(root));
        run("M3.3-REVIEW114 #3 #9 sound at the start of the audio keeps the first word; a click at a word end is no onset", ReviewOnsetEdges);
        run("M3.3-REVIEW114 #5 the zero-duration and overrun recoveries check every byte token of a joined character", () => ReviewByteTokenTimes(root));
        run("M3.3-REVIEW114 #6 a segment starting at its first word's DTW end does not give that word the pause before it", ReviewEqualBoundary);
        run("M3.3-REVIEW114 #7 runs without token lists or without any checked word are refused with the reason", () => ReviewNoWords(root));
        run("M3.3-REVIEW114 #10 a test filter that matches nothing fails the run", () => ReviewFilterMatchesNothing(root));
        // Codex re-review in docs/115.
        run("M3.3-REVIEW115 #1 #2 overlapping raw segments and zero-length tokens keep their own word times", () => ReviewOwnTimes(root));
        run("M3.3-REVIEW115 #3 a rebuilt word list uses the time source its run chose", () => ReviewRunTimeSource(root));
        run("M3.3-REVIEW115 #4 an impossible token probability is left out and never fails a saved recognition", () => ReviewProbability(root));
        run("M3.3-REVIEW115 #7 #8 a click at the end of the audio is no onset; with no word before, the time before counts as silence", ReviewOnsetEnds);
        // Codex review of s6, also in docs/115.
        run("M3.3-REVIEW115-S6 #1 a beginning found at the bottom of the DTW look-back starts the word there", () => ReviewOnsetAtBound(root));
        run("M3.3-REVIEW115-S6 #2 after an overlapping raw segment a first word keeps its own start whatever its end", () => ReviewOverlapEnds(root));
        run("M3.3-REVIEW115-S6 #3 a token time that is null leaves only its own segment without words", () => ReviewTokenFields(root));
    }

    // ---------- fixture (runs inside the synthetic CLI process) ----------

    internal static int FixtureHelp()
    {
        // The option lines that matter, as whisper-cli b5130 prints them (to stderr).
        Console.Error.WriteLine("usage: whisper-cli [options] file0 file1 ...");
        Console.Error.WriteLine("  -dtw MODEL --dtw MODEL            [       ] compute token-level timestamps");
        Console.Error.WriteLine("  -fa,       --flash-attn           [true   ] enable flash attention");
        Console.Error.WriteLine("  -nfa,      --no-flash-attn        [false  ] disable flash attention");
        return 0;
    }

    // A token of the fixture: text, raw offsets in ms, DTW time in centiseconds (written only when -dtw was given, unless
    // the variant stands for a CLI that returns DTW times unasked) and probability.
    private sealed record FixtureToken(string Text, long From, long To, int Dtw, double P = 0.75);
    private sealed record FixtureSegment(long From, long To, string Text, params FixtureToken[] Tokens);

    private static (FixtureSegment[] Segments, bool DtwUnasked) FixtureVariant(string variant) => variant switch
    {
        "split" => ([new(0, 6000, " First one. Second two.", new(" First", 0, 1000, 250), new(" one", 1000, 2000, 290), new(".", 2000, 2100, 310),
            new(" Second", 2100, 4000, 470), new(" two", 4000, 5000, 530), new(".", 5000, 5100, 540))], false),
        // docs/115 #1: raw segments that overlap (0-9.5 s, then 1-2 s and 2.5-3.5 s), every token inside its own segment.
        "overlap" => ([new(0, 9500, " Long.", new FixtureToken(" Long.", 0, 9500, -1)),
            new(1000, 2000, " Early words.", new(" Early", 1000, 1500, -1), new(" words.", 1500, 2000, -1)),
            new(2500, 3500, " Next.", new FixtureToken(" Next.", 2500, 3500, -1))], false),
        // docs/115 #2: a segment whose first token has no length, a sound in the pause before it.
        "zero-token" => ([new(0, 1000, " First.", new FixtureToken(" First.", 0, 1000, -1)),
            new(5000, 6000, " Middle last.", new(" Middle", 5000, 5000, -1), new(" last.", 5500, 6000, -1))], false),
        // docs/115 #3: a CLI that returns DTW times it was not asked for; DTW far past its segment.
        "unasked-dtw" => ([new(0, 1000, " Safe.", new FixtureToken(" Safe.", 100, 800, 60))], true),
        "invalid-dtw" => ([new(0, 1000, " Safe.", new FixtureToken(" Safe.", 100, 800, 800))], false),
        // docs/115 #4: a probability that parses but is no probability.
        "bad-probability" => ([new(0, 1000, " Valid words.", new(" Valid", 100, 450, 40, 1e30), new(" words.", 450, 900, 88))], false),
        // docs/115, review of s6 #1: a segment starting at its first word's DTW end (5.0 s), the beginning looked for from 4.0 s.
        "onset-bound" => ([new(0, 1200, " First.", new FixtureToken(" First.", 0, 1100, 100)),
            new(5000, 6000, " Spoken word.", new(" Spoken", 5000, 5300, 500), new(" word.", 5300, 5950, 584))], false),
        // #2: overlap-<ms>: after a segment ending at 9.5 s, an overlapping one whose first token runs from 1.0 s to <ms>.
        _ when variant.StartsWith("overlap-", StringComparison.Ordinal) => ([new(0, 9500, " Long.", new FixtureToken(" Long.", 0, 9500, -1)),
            new(1000, 11000, " Measured word.", new(" Measured", 1000, long.Parse(variant["overlap-".Length..]), -1), new(" word.", 9600, 10600, -1))], false),
        // #3: offset-null / offset-missing: the middle segment's token without a start (see WriteFixture).
        "offset-null" or "offset-missing" => ([new(0, 1000, " Good.", new FixtureToken(" Good.", 0, 900, -1)),
            new(1000, 2000, " Affected.", new FixtureToken(" Affected.", 1100, 1900, -1)),
            new(2000, 3000, " Good again.", new(" Good", 2000, 2400, -1), new(" again.", 2400, 2800, -1))], false),
        _ =>([new(0, 3500, " Hello world.", new(" Hello", 0, 1500, 250), new(" world", 1500, 3000, 290), new(".", 3000, 3100, 300)),
            new(3500, 6000, " Second part.", new(" Second", 3500, 4500, 470), new(" part", 4500, 5500, 530), new(".", 5500, 5600, 545))], false)
    };

    internal static int WriteFixture(string output, string behavior, string[] args)
    {
        int dtwIndex = Array.IndexOf(args, "-dtw");
        bool dtw = dtwIndex >= 0;
        if (dtw && (dtwIndex + 1 >= args.Length || args[dtwIndex + 1] != "base" || !args.Contains("-nfa"))) return 95;
        var (segments, unasked) = FixtureVariant(behavior["synthetic-m33-".Length..]);
        var srt = new StringBuilder();
        for (int i = 0; i < segments.Length; i++) srt.Append($"{i + 1}\n{Time(segments[i].From)} --> {Time(segments[i].To)}\n{segments[i].Text.Trim()}\n\n");
        File.WriteAllText(output + ".srt", srt.ToString(), new UTF8Encoding(false));
        File.WriteAllText(output + ".txt", string.Join('\n', segments.Select(s => s.Text.Trim())), new UTF8Encoding(false));
        int id = 1000;
        string json = JsonSerializer.Serialize(new
        {
            model = new { multilingual = true }, result = new { language = "en" },
            transcription = segments.Select(s => new
            {
                offsets = new { from = s.From, to = s.To }, text = s.Text,
                tokens = new object[] { new { id = 50364, text = "[_BEG_]", offsets = new { from = s.From, to = s.From }, p = 0.5, t_dtw = -1 } }
                    .Concat(s.Tokens.Select(t => (object)new { id = t.Text == "." ? 13 : id++, text = t.Text, offsets = new { from = t.From, to = t.To },
                        p = t.P, t_dtw = dtw || unasked ? t.Dtw : -1 }))
            })
        });
        // The middle segment's token (after the [_BEG_] control token) loses its start: written as null, or left out.
        if (behavior.EndsWith("-offset-null", StringComparison.Ordinal) || behavior.EndsWith("-offset-missing", StringComparison.Ordinal))
        {
            var document = JsonNode.Parse(json)!;
            var offsets = document["transcription"]![1]!["tokens"]![1]!["offsets"]!.AsObject();
            if (behavior.EndsWith("-null", StringComparison.Ordinal)) offsets["from"] = null; else offsets.Remove("from");
            json = document.ToJsonString();
        }
        File.WriteAllText(output + ".json", json, new UTF8Encoding(false));
        return 0;
    }

    private static string Time(long value) => $"00:00:{value / 1000:D2},{value % 1000:D3}";

    // ---------- component tests ----------

    private static byte[] Header(int vocabulary, int audioState, int audioHead, int audioLayer, int textState, int textHead, int textLayer, int mels,
        int audioContext = 1500, int textContext = 448)
    {
        var bytes = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x67676d6c);
        int[] values = [vocabulary, audioContext, audioState, audioHead, audioLayer, textContext, textState, textHead, textLayer, mels, 1];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4 + i * 4), values[i]);
        return bytes;
    }

    private static string? Preset(byte[] header, string name = "model.bin") => WhisperModelPreset.Read(new MemoryStream(header), name);

    private static void ModelPresets()
    {
        Need(Preset(Header(51865, 384, 6, 4, 384, 6, 4, 80)) == "tiny" && Preset(Header(51864, 384, 6, 4, 384, 6, 4, 80)) == "tiny.en", "tiny");
        Need(Preset(Header(51865, 512, 8, 6, 512, 8, 6, 80)) == "base" && Preset(Header(51864, 512, 8, 6, 512, 8, 6, 80)) == "base.en", "base");
        Need(Preset(Header(51865, 768, 12, 12, 768, 12, 12, 80)) == "small" && Preset(Header(51865, 1024, 16, 24, 1024, 16, 24, 80)) == "medium", "small/medium");
        Need(Preset(Header(51864, 1024, 16, 24, 1024, 16, 24, 80)) == "medium.en", "medium.en");
        Need(Preset(Header(51865, 1280, 20, 32, 1280, 20, 32, 80), "ggml-large-v2.bin") == "large.v2" &&
            Preset(Header(51865, 1280, 20, 32, 1280, 20, 32, 80), "ggml-large-v1.bin") == "large.v1", "large v1/v2");
        Need(Preset(Header(51866, 1280, 20, 32, 1280, 20, 32, 128)) == "large.v3" && Preset(Header(51866, 1280, 20, 32, 1280, 20, 4, 128)) == "large.v3.turbo", "large v3/turbo");
        // Distilled (two decoder layers), English-only large, wrong context, wrong magic, truncated: no preset.
        Need(Preset(Header(51866, 1280, 20, 32, 1280, 20, 2, 128)) is null && Preset(Header(51864, 1280, 20, 32, 1280, 20, 32, 80)) is null &&
            Preset(Header(51865, 512, 8, 6, 512, 8, 6, 80, audioContext: 1000)) is null && Preset(Encoding.ASCII.GetBytes("synthetic-success")) is null &&
            Preset(Header(51865, 512, 8, 6, 512, 8, 6, 80)[..40]) is null, "unknown model got a preset");
        var stream = new MemoryStream(Header(51865, 512, 8, 6, 512, 8, 6, 80)) { Position = 17 };
        Need(WhisperModelPreset.Read(stream, "x") == "base" && stream.Position == 17, "header read moved the stream");
    }

    private static void HelpOptions()
    {
        var b5130 = WhisperDtwSupport.Parse("  -dtw MODEL --dtw MODEL            [       ] compute token-level timestamps\n" +
            "  -fa,       --flash-attn           [true   ] enable flash attention\n  -nfa,      --no-flash-attn        [false  ] disable flash attention\n" +
            "  -nf,       --no-fallback          [false  ] do not use temperature fallback while decoding\n");
        Need(b5130.Dtw && b5130.NoFlashAttention && b5130.FlashAttentionDefaultOn, "b5130 help misread");
        var older = WhisperDtwSupport.Parse("  -dtw MODEL --dtw MODEL [ ] x\r\n  -fa,  --flash-attn [false  ] enable flash attention\r\n");
        Need(older.Dtw && !older.NoFlashAttention && !older.FlashAttentionDefaultOn, "opt-in flash attention misread");
        var stuck = WhisperDtwSupport.Parse("  -dtw MODEL --dtw MODEL [ ] x\n  -fa, --flash-attn [true ] enable\n");
        Need(stuck.Dtw && !stuck.NoFlashAttention && stuck.FlashAttentionDefaultOn, "flash attention that cannot be disabled misread");
        Need(!WhisperDtwSupport.Parse("  -nf, --no-fallback [false] x\n  -ojf, --output-json-full\n").Dtw, "no DTW option misread");
        var plan = WhisperDtwSupport.PlanAsync(false, "base", "unused.exe", new string('0', 64), CancellationToken.None).GetAwaiter().GetResult();
        Need(!plan.Requested && !plan.Applied && plan.Arguments.Count == 0, "switch off still asked for DTW");
        plan = WhisperDtwSupport.PlanAsync(true, null, "unused.exe", new string('0', 64), CancellationToken.None).GetAwaiter().GetResult();
        Need(plan.Requested && !plan.Applied && plan.Reason.Contains("未能从模型文件认出"), "unknown model still asked for DTW");
    }

    private static byte[] Json(params object[] parts)
    {
        var bytes = new List<byte>();
        foreach (object part in parts) bytes.AddRange(part is byte[] raw ? raw : Encoding.UTF8.GetBytes((string)part));
        return bytes.ToArray();
    }

    private static string Token(int id, long from, long to, long dtw, double p) =>
        $"\",\"id\":{id},\"offsets\":{{\"from\":{from},\"to\":{to}}},\"p\":{p.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"t_dtw\":{dtw}}}";

    private static void ByteSplitTokens()
    {
        // 𠀀 (U+20000) as F0 A0 | 80 80, 語 as E8 | AA | 9E, é escaped as \u00e9, 𠀀 again as an escaped surrogate pair.
        byte[] json = Json("{\"model\":{\"multilingual\":true},\"result\":{\"language\":\"zh\"},\"transcription\":[{\"offsets\":{\"from\":0,\"to\":1000},\"text\":\"",
            Encoding.UTF8.GetBytes("𠀀語é𠀀"), "\",\"tokens\":[",
            "{\"text\":\"[_BEG_]", Token(50364, 0, 0, -1, 0.5), ",",
            "{\"text\":\"", new byte[] { 0xf0, 0xa0 }, Token(100, 0, 100, 10, 0.2), ",",
            "{\"text\":\"", new byte[] { 0x80, 0x80 }, Token(101, 100, 200, 20, 0.4), ",",
            "{\"text\":\"", new byte[] { 0xe8 }, Token(102, 200, 300, 30, 0.6), ",",
            "{\"text\":\"", new byte[] { 0xaa }, Token(103, 300, 400, 40, 0.6), ",",
            "{\"text\":\"", new byte[] { 0x9e }, Token(104, 400, 500, 50, 0.6), ",",
            "{\"text\":\"\\u00e9", Token(105, 500, 600, 60, 1.0), ",",
            "{\"text\":\"\\ud840\\udc00", Token(106, 600, 700, 70, 1.0), "]}]}");
        var result = WhisperTokenJson.Parse(json, CancellationToken.None);
        var units = result.Segments.Single().Units!;
        Need(result.Multilingual && result.Language == "zh" && result.HasDtw, "header fields lost");
        Need(units.Select(u => u.Text).SequenceEqual(["𠀀", "語", "é", "𠀀"]), "split characters not joined: " + string.Join("|", units.Select(u => u.Text)));
        Need(units[0] is { FromMs: 0, ToMs: 200, DtwMs: 200, ProbabilityCount: 2 } && Math.Abs(units[0].ProbabilitySum - 0.6) < 1e-9 &&
            units[1] is { FromMs: 200, ToMs: 500, DtwMs: 500, ProbabilityCount: 3 } && units[3].End == "𠀀語é𠀀".Length, "joined unit times or positions wrong");
        // A character that never completes, or a control token inside one, leaves only that segment without units.
        byte[] broken = Json("{\"model\":{\"multilingual\":true},\"transcription\":[{\"offsets\":{\"from\":0,\"to\":1000},\"text\":\"x\",\"tokens\":[",
            "{\"text\":\"", new byte[] { 0xe8 }, Token(100, 0, 100, -1, 0.5), ",{\"text\":\"[_TT_5]", Token(50369, 100, 100, -1, 0.5), "]},",
            "{\"offsets\":{\"from\":1000,\"to\":2000},\"text\":\"ok\",\"tokens\":[{\"text\":\"ok", Token(200, 1000, 2000, -1, 0.5), "]}]}");
        var partial = WhisperTokenJson.Parse(broken, CancellationToken.None);
        Need(partial.Segments[0].Units is null && partial.Segments[1].Units!.Single().Text == "ok" && !partial.HasDtw, "a broken character spoiled other segments");
        Need(WhisperTokenJson.Completeness([0xe8, 0xaa]) == WhisperTokenJson.Utf8State.Incomplete &&
            WhisperTokenJson.Completeness([0xaa]) == WhisperTokenJson.Utf8State.Invalid &&
            WhisperTokenJson.Completeness([0x61, 0xff]) == WhisperTokenJson.Utf8State.Invalid, "UTF-8 completeness misjudged");
    }

    private static void ByteSplitSentences(string root)
    {
        string meeting = M3TranscriptTests.Meeting(root, "byte-split-sentences");
        string srt = M3TranscriptTests.Input(meeting, "raw.srt", "1\n00:00:00,000 --> 00:00:02,000\n第一句。𠀀語。\n");
        string json = Path.Combine(meeting, "raw.json");
        File.WriteAllBytes(json, Json("{\"model\":{\"multilingual\":true},\"transcription\":[{\"offsets\":{\"from\":0,\"to\":2000},\"text\":\"",
            Encoding.UTF8.GetBytes("第一句。𠀀語。"), "\",\"tokens\":[",
            "{\"text\":\"第一句", Token(100, 0, 700, -1, 0.5), ",{\"text\":\"。", Token(101, 700, 800, -1, 0.5), ",",
            "{\"text\":\"", new byte[] { 0xf0, 0xa0 }, Token(102, 1000, 1200, -1, 0.5), ",{\"text\":\"", new byte[] { 0x80, 0x80 }, Token(103, 1200, 1400, -1, 0.5), ",",
            "{\"text\":\"語。", Token(104, 1400, 2000, -1, 0.5), "]}]}"));
        var method = typeof(TranscriptService).GetMethod("ImportWhisper", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(TranscriptImportRequest), typeof(string), typeof(CancellationToken)], null)!;
        var revision = (TranscriptRevision)method.Invoke(null, [new TranscriptImportRequest(meeting, "byte-split", 3000, srt, IsSynthetic: true), json, CancellationToken.None])!;
        Need(revision.Segments.Select(s => (s.StartMs, s.EndMs, s.Text)).SequenceEqual(new (long?, long?, string)[] { (0L, 800L, "第一句。"), (1000L, 2000L, "𠀀語。") }) &&
            !revision.Warnings.Any(w => w.StartsWith("未取得可核对的完整 token 时间", StringComparison.Ordinal)), "split character still dropped sentence splitting");
    }

    private static WhisperTokenUnit[] Units(params (string Text, long From, long To, long? Dtw)[] tokens)
    {
        int end = 0;
        return tokens.Select(t => new WhisperTokenUnit(t.Text, end += t.Text.Length, t.From, t.To, t.Dtw, 0.5, 1)).ToArray();
    }

    private static string[] Words(params string[] texts) =>
        WhisperWordTimeline.Group(Units(texts.Select(t => (t, 0L, 0L, (long?)null)).ToArray()))
            .Select(w => string.Concat(texts[w.First..(w.Last + 1)])).ToArray();

    private static void EnglishWords()
    {
        string[] Check(string[] tokens, string[] expected)
        {
            var words = Words(tokens);
            Need(words.SequenceEqual(expected) && string.Concat(words) == string.Concat(tokens),
                "English words: " + string.Join("|", words) + " expected " + string.Join("|", expected));
            return words;
        }
        Check([" Good", " morning", ",", " every", "one", "."], [" Good", " morning,", " everyone."]);
        Check([" It", " grew", " 3", ".", "5", "%", "."], [" It", " grew", " 3.5%."]);
        Check([" the", " U", ".", "S", ".", " economy"], [" the", " U.S.", " economy"]);
        Check([" He", " said", " \"", "yes", "\"", " (", "really", ")"], [" He", " said", " \"yes\"", " (really)"]);
        Check([" don", "'t", " stop"], [" don't", " stop"]);
        Check([" well", "-", "known"], [" well-known"]);
        Check([",", " so"], [", so"]);
    }

    private static void ChineseWords()
    {
        void Check(string[] tokens, string[] expected)
        {
            var words = Words(tokens);
            Need(words.SequenceEqual(expected) && string.Concat(words) == string.Concat(tokens),
                "Chinese words: " + string.Join("|", words) + " expected " + string.Join("|", expected));
        }
        Check(["日本", "原", "则", "，", "表示"], ["日本", "原", "则，", "表示"]);
        Check(["在", "Zoom", "上", "开", "会", "。"], ["在", "Zoom", "上", "开", "会。"]);
        Check(["自", "19", "88", "年", "以", "来"], ["自", "1988", "年", "以", "来"]);
        Check(["表示", " ", "核", "电"], ["表示", " 核", "电"]);
        Check(["增", "长", "3", ".", "5", "%", "。"], ["增", "长", "3.5%。"]);
        Check(["「", "好", "」"], ["「好」"]);
    }

    private static void DtwTimes()
    {
        var json = new WhisperJsonResult(true, "en",
        [
            new(" Good morning, all.", 0, 9500, Units((" Good", 0, 890, 3280), (" morning", 890, 2450, 3620), (",", 2450, 2890, 4000),
                (" all", 3140, 4680, 4620), (".", 4680, 4720, 5220))),
            new(" Next", 9500, 12000, Units((" Next", 9500, 10420, 12040))),
            new(" Back", 12000, 13000, Units((" Back", 12000, 12500, 11000))),
            new(" Gone", 13000, 14000, null)
        ]);
        var timeline = WhisperWordTimeline.Build(json, CuesOf(json), true, null, 20000, CancellationToken.None);
        var words = timeline.Segments.Where(s => s.Words is not null).SelectMany(s => s.Words!).ToArray();
        Need(words.Select(w => (w.Text, w.StartMs, w.EndMs)).SequenceEqual(
            [(" Good", 0L, 3280L), (" morning,", 3280L, 3620L), (" all.", 3620L, 4620L), (" Next", 9500L, 12040L), (" Back", 12040L, 12040L)]),
            "DTW words: " + string.Join("; ", words.Select(w => $"{w.Text} {w.StartMs}-{w.EndMs}")));
        Need(words[1].PunctuationEndMs == 4000 && words[2].PunctuationEndMs == 5220 && words[0].PunctuationEndMs == 3280, "punctuation time lost");
        Need(timeline.TimeSource == "dtw" && timeline.SegmentsWithoutWords == 1 && timeline.WordCount == 5 && !timeline.OnsetFromAudio, "timeline summary wrong");
        // Without DTW, or with a word missing its DTW time, the raw token offsets time that segment.
        var offsets = WhisperWordTimeline.Build(json, CuesOf(json), false, null, 20000, CancellationToken.None);
        Need(offsets.Segments[0].Words!.Select(w => (w.StartMs, w.EndMs)).SequenceEqual([(0L, 890L), (890L, 2450L), (3140L, 4680L)]) &&
            offsets.TimeSource == "token-offsets", "token offset words wrong");
        var mixedJson = json with { Segments = [json.Segments[0], new(" Odd", 9500, 12000, Units((" Odd", 9500, 10000, null)))] };
        var mixed = WhisperWordTimeline.Build(mixedJson, CuesOf(mixedJson), true, null, 20000, CancellationToken.None);
        Need(mixed.TimeSource == "mixed" && mixed.SegmentsWithoutDtw == 1 && mixed.Segments[1].Words![0] is { StartMs: 9500, EndMs: 10000 }, "mixed timeline wrong");
        // Times past the audio are not cut to its end: those segments keep their text without words (docs/114 #2).
        var past = WhisperWordTimeline.Build(json, CuesOf(json), true, null, 4000, CancellationToken.None);
        Need(past.WordCount == 0 && past.Segments.All(s => s.Words is null), "times past the audio were cut instead of refused");
    }

    // The SRT cues a raw JSON stands for, as whisper-cli writes both: the same text (trimmed) and times.
    private static List<TranscriptSegment> CuesOf(WhisperJsonResult json) =>
        json.Segments.Select((s, i) => new TranscriptSegment($"segment-{i + 1:D6}", s.FromMs, s.ToMs, null, "unknown", s.Text.Trim(), "approximate")).ToList();

    private static SpeechEnergy Energy(int frames, params (int From, int To, float Db)[] spans)
    {
        var levels = Enumerable.Repeat(-120f, frames).ToArray();
        foreach (var (from, to, db) in spans) for (int i = from; i < to; i++) levels[i] = db;
        return new SpeechEnergy(levels);
    }

    private static void SpeechOnsets()
    {
        // Silence then speech at 3.0 s: the onset is 3.0 s.
        Need(Energy(400, (150, 200, -20)).FindOnset(0, 3280) == 3000, "clear onset missed");
        // The tail of the previous word, a silence, then this word: the onset is after the silence.
        Need(Energy(400, (0, 6, -20), (25, 60, -18)).FindOnset(0, 1200) == 500, "previous word tail taken as onset");
        // A gap shorter than 240 ms is part of the speech: no onset.
        Need(Energy(400, (0, 20, -20), (30, 60, -20)).FindOnset(0, 1200) is null, "short gap taken as silence");
        // Steady noise 5 dB under the speech: no clear silence, nothing moves.
        Need(Energy(400, (0, 400, -25), (150, 200, -20)).FindOnset(0, 3900) is null, "noise treated as silence");
        // Quiet background 25 dB under the speech still counts as silence.
        Need(Energy(400, (0, 400, -45), (150, 200, -20)).FindOnset(0, 3900) == 3000, "quiet background blocked the onset");
        // All quiet: nothing to find. Sound that starts only after the word end is not used.
        Need(Energy(400).FindOnset(0, 3000) is null && Energy(400, (151, 200, -20)).FindOnset(0, 3000) is null, "onset past the end");
        // A word end placed one frame into the sound still finds it.
        Need(Energy(400, (149, 200, -20)).FindOnset(0, 3000) == 2980, "a sound starting just before the end was missed");
        // A DTW end that lands in the next word ("ask" ... "not" with one time): the first beginning is the word's own.
        Need(Energy(400, (0, 5, -20), (20, 40, -18), (55, 60, -22)).FindOnset(0, 1220) == 400, "a late DTW end pushed the start into the next word");
        // A click in the silence is not a beginning.
        Need(Energy(400, (30, 31, -10), (60, 90, -20)).FindOnset(0, 1800) == 1200, "a click was taken as the beginning");
        // Timeline: the first word moves to 2.9 s, a word that follows without silence stays where the previous one ended.
        var json = new WhisperJsonResult(true, "en", [new(" Good morning", 0, 9000, Units((" Good", 0, 890, 3280), (" morning", 890, 2450, 3620)))]);
        var words = WhisperWordTimeline.Build(json, CuesOf(json), true, Energy(500, (150, 190, -20)), 10000, CancellationToken.None).Segments[0].Words!;
        Need(words[0] is { StartMs: 2900, EndMs: 3280, StartFromOnset: true } && words[1] is { StartMs: 3280, StartFromOnset: false }, "onset start wrong");
    }

    private static void SettingsDefault(string root)
    {
        var old = JsonSerializer.Deserialize<WhisperConfiguration>("{\"ExecutablePath\":\"a.exe\",\"ModelPath\":\"m.bin\",\"Language\":\"zh\"}")!;
        Need(old.WordTimestamps, "settings without the field read as off");
        var off = old with { WordTimestamps = false };
        Need(!JsonSerializer.Deserialize<WhisperConfiguration>(JsonSerializer.Serialize(off))!.WordTimestamps, "off did not round trip");
        string app = Path.Combine(root, "settings-app"); Directory.CreateDirectory(app);
        string settings = Path.Combine(root, "settings-user.json");
        File.WriteAllText(settings, "{\"ExecutablePath\":\"C:\\\\tools\\\\whisper-cli.exe\",\"ModelPath\":\"C:\\\\models\\\\ggml-base.bin\"}");
        Need(PortableWhisperConfiguration.Load(settings, app)!.WordTimestamps, "portable settings without the field read as off");
        var local = LocalTranscriptionConfiguration.FromWhisper(off);
        Need(!local.WordTimestamps, "the switch was lost on the way to the adapter");
        string meeting = M3TranscriptTests.Meeting(root, "settings-meeting");
        MeetingWhisperSettingsStore.SaveAttemptConfiguration(meeting, off with { ExecutablePath = "", ModelPath = "", Language = "zh" }, app);
        Need(MeetingWhisperSettingsStore.LoadExisting(meeting, app)!.Configuration!.WordTimestamps == false, "meeting settings lost the switch");
    }

    // ---------- end to end through WhisperTranscriber and the synthetic CLI ----------

    private static string Model(string meeting, string variant)
    {
        string path = Path.Combine(meeting, "ggml-base-synthetic.bin");
        File.WriteAllBytes(path, [.. Header(51865, 512, 8, 6, 512, 8, 6, 80), .. Encoding.ASCII.GetBytes("synthetic-m33-" + variant)]);
        return path;
    }

    // A 16 kHz WAV of the given length: a 440 Hz tone in the given spans (ms), digital silence elsewhere.
    private static string ToneWave(string meeting, int durationMs, params (int From, int To)[] tones)
    {
        string file = Path.Combine(meeting, "audio-16k.wav");
        using var writer = new BinaryWriter(File.Create(file));
        const int rate = 16000; int samples = durationMs * 16;
        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(samples * 2 + 36); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(samples * 2);
        for (int i = 0; i < samples; i++)
        {
            bool tone = tones.Any(span => i / 16 >= span.From && i / 16 < span.To);
            writer.Write(tone ? (short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 8000) : (short)0);
        }
        return file;
    }

    // 6 s: silence 0-2 s, tone 2-3 s, silence 3-4 s, tone 4-5.5 s, silence.
    private static WhisperRunResult Run(string meeting, string variant, bool wordTimes) => Run(meeting, variant, wordTimes, 6000, (2000, 3000), (4000, 5500));

    private static WhisperRunResult Run(string meeting, string variant, bool wordTimes, int durationMs, params (int From, int To)[] tones)
    {
        string wave = ToneWave(meeting, durationMs, tones);
        var config = new WhisperConfiguration(Path.Combine(AppContext.BaseDirectory, "ProjectEcho.Tests.exe"), Model(meeting, variant),
            "en", ModelName: "ggml-base-synthetic", ModelLicenseAcknowledged: true, WordTimestamps: wordTimes);
        var result = WhisperTranscriber.RunAsync(new(meeting, Path.GetFileName(meeting), durationMs, wave, M3TranscriptTests.Hash(wave), config, true)).GetAwaiter().GetResult();
        Need(result.Status == "Succeeded" && result.Revision is not null, "synthetic run failed: " + result.Message);
        return result;
    }

    private static void EndToEnd(string root, bool wordTimes)
    {
        string meeting = M3TranscriptTests.Meeting(root, wordTimes ? "dtw-run" : "token-run");
        var result = Run(meeting, "two", wordTimes);
        var revision = result.Revision!;
        string[] arguments = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(result.AttemptDirectory, "whisper-output-arguments.json")))!;
        int dtw = Array.IndexOf(arguments, "-dtw");
        Need(wordTimes ? dtw >= 0 && arguments[dtw + 1] == "base" && arguments.Contains("-nfa") : dtw < 0 && !arguments.Contains("-nfa"),
            "DTW arguments wrong: " + string.Join(' ', arguments));
        var cues = revision.Segments.Select(s => (s.StartMs, s.EndMs, s.Text)).ToArray();
        // With DTW both starts move to the tone (2.0 s, 4.0 s) minus 0.1 s; the token offsets put "Hello" wholly in the
        // silence, so without DTW only the second subtitle can move.
        (long?, long?, string)[] expected = wordTimes ? [(1900L, 3500L, "Hello world."), (3900L, 6000L, "Second part.")]
            : [(0L, 3500L, "Hello world."), (3900L, 6000L, "Second part.")];
        Need(cues.SequenceEqual(expected), "subtitle times: " + string.Join("; ", cues.Select(c => $"{c.StartMs}-{c.EndMs} {c.Text}")));
        using (var attempt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.AttemptDirectory, "attempt.json"))))
        {
            var block = attempt.RootElement.GetProperty("wordTimestamps");
            Need(attempt.RootElement.GetProperty("schemaVersion").GetString() == "m3-whisper-attempt-2" &&
                block.GetProperty("requested").GetBoolean() == wordTimes && block.GetProperty("dtwApplied").GetBoolean() == wordTimes &&
                block.GetProperty("timeSource").GetString() == (wordTimes ? "dtw" : "token-offsets") &&
                block.GetProperty("speechOnsetFromAudio").GetBoolean() && block.GetProperty("wordsFile").GetString() == "words.json" &&
                block.GetProperty("wordsSha256").GetString() == M3TranscriptTests.Hash(Path.Combine(result.AttemptDirectory, "words.json")) &&
                (wordTimes ? block.GetProperty("modelPreset").GetString() == "base" : block.GetProperty("modelPreset").ValueKind == JsonValueKind.Null),
                "attempt.json word-time record wrong: " + block.GetRawText());
        }
        string saved = Path.Combine(result.AttemptDirectory, "words.json");
        using (var words = JsonDocument.Parse(File.ReadAllBytes(saved)))
        {
            var rootElement = words.RootElement;
            var all = rootElement.GetProperty("segments").EnumerateArray().SelectMany(s => s.GetProperty("words").EnumerateArray())
                .Select(w => (w.GetProperty("word").GetString()!, w.GetProperty("start").GetDecimal(), w.GetProperty("end").GetDecimal())).ToArray();
            var expectedWords = wordTimes
                ? new[] { (" Hello", 1.9m, 2.5m), (" world.", 2.5m, 2.9m), (" Second", 3.9m, 4.7m), (" part.", 4.7m, 5.3m) }
                : [(" Hello", 0m, 1.5m), (" world.", 1.9m, 3m), (" Second", 3.9m, 4.5m), (" part.", 4.5m, 5.5m)];
            Need(all.SequenceEqual(expectedWords), "words: " + string.Join("; ", all.Select(w => $"{w.Item1} {w.Item2}-{w.Item3}")));
            var block = rootElement.GetProperty("projectecho");
            Need(rootElement.GetProperty("text").GetString() == " Hello world. Second part." && rootElement.GetProperty("language").GetString() == "en" &&
                rootElement.GetProperty("segments")[0].GetProperty("start").GetDecimal() == all[0].Item2 &&
                block.GetProperty("revisionId").GetString() == revision.RevisionId && block.GetProperty("source").GetString() == "original-recognition" &&
                block.GetProperty("meetingId").GetString() == Path.GetFileName(meeting) &&
                !block.GetProperty("rebuiltWithoutAudio").GetBoolean() && block.GetProperty("words").GetInt32() == 4,
                "words.json layout wrong");
        }
        string exports = Path.Combine(root, (wordTimes ? "dtw" : "token") + "-exports"); Directory.CreateDirectory(exports);
        var exported = WhisperWordExporter.Export(meeting, revision.RevisionId, Path.Combine(exports, "original.json"));
        Need(exported is { Rebuilt: false, SpeechOnsetFromAudio: true, Words: 4 } && exported.TimeSource == (wordTimes ? "dtw" : "token-offsets") &&
            File.ReadAllBytes(exported.Path).SequenceEqual(File.ReadAllBytes(saved)), "export of the recognition differs from words.json");
        // An edited subtitle exports the original recognition, also after the recognition subtitle itself is deleted.
        var edited = TranscriptService.CreateEditedRevision(meeting, revision.RevisionId,
            revision.Segments.Select(s => s with { Text = "edited " + s.Text, StartMs = s.StartMs + 10, TimestampQuality = "approximate" }).ToArray(), name: "edited");
        Need(File.ReadAllBytes(WhisperWordExporter.Export(meeting, edited.RevisionId, Path.Combine(exports, "edited.json")).Path).SequenceEqual(File.ReadAllBytes(saved)),
            "an edited subtitle changed the word export");
        TranscriptService.DeleteRevision(meeting, revision.RevisionId);
        Need(TranscriptService.Load(meeting, edited.RevisionId).OriginalFile.Contains("/source-", StringComparison.Ordinal) &&
            File.ReadAllBytes(WhisperWordExporter.Export(meeting, edited.RevisionId, Path.Combine(exports, "after-delete.json")).Path).SequenceEqual(File.ReadAllBytes(saved)),
            "the export lost its recognition after the original subtitle was deleted");
        // A saved list changed after the run (docs/114 #8: its first segment removed, still valid JSON) no longer has the
        // hash in attempt.json: the run is rebuilt with every segment instead of exporting the changed file.
        byte[] kept = File.ReadAllBytes(saved);
        var changedList = System.Text.Json.Nodes.JsonNode.Parse(kept)!;
        changedList["segments"]!.AsArray().RemoveAt(0);
        File.WriteAllText(saved, changedList.ToJsonString(), new UTF8Encoding(false));
        var changed = WhisperWordExporter.Export(meeting, edited.RevisionId, Path.Combine(exports, "changed.json"));
        using (var words = JsonDocument.Parse(File.ReadAllBytes(changed.Path)))
            Need(changed is { Rebuilt: true, Words: 4, Segments: 2, SegmentsWithoutWords: 0 } && words.RootElement.GetProperty("segments").GetArrayLength() == 2,
                "a changed word list was exported as saved");
        File.WriteAllBytes(saved, kept);
        // Without words.json (runs before M3.3, or a failed write) the list is rebuilt from the token JSON, without the audio onset.
        File.Delete(saved);
        var rebuilt = WhisperWordExporter.Export(meeting, edited.RevisionId, Path.Combine(exports, "rebuilt.json"));
        using (var words = JsonDocument.Parse(File.ReadAllBytes(rebuilt.Path)))
        {
            var first = words.RootElement.GetProperty("segments")[0].GetProperty("words")[0];
            Need(rebuilt is { Rebuilt: true, SpeechOnsetFromAudio: false } && rebuilt.TimeSource == (wordTimes ? "dtw" : "token-offsets") &&
                first.GetProperty("start").GetDecimal() == 0m && first.GetProperty("end").GetDecimal() == (wordTimes ? 2.5m : 1.5m) &&
                words.RootElement.GetProperty("projectecho").GetProperty("rebuiltWithoutAudio").GetBoolean(), "rebuilt export wrong");
        }
        // A subtitle imported by hand has no recognition run; an export into a meeting folder is refused.
        string manual = M3TranscriptTests.Input(meeting, "manual.srt", "1\n00:00:01,000 --> 00:00:02,000\nmanual\n");
        var imported = TranscriptService.Import(new(meeting, Path.GetFileName(meeting), 6000, manual, IsSynthetic: true));
        try { WhisperWordExporter.EnsureAvailable(meeting, imported.RevisionId); throw new Exception("a manual import offered word times"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("不是本机识别", StringComparison.Ordinal)) { }
        M3TranscriptTests.Reject(() => WhisperWordExporter.Export(meeting, edited.RevisionId, Path.Combine(meeting, "inside.json")));
        M3TranscriptTests.Reject(() => WhisperWordExporter.Export(meeting, edited.RevisionId, Path.Combine(exports, "wrong.srt")));
    }

    private static void SentenceSplit(string root)
    {
        string meeting = M3TranscriptTests.Meeting(root, "dtw-sentences");
        var cues = Run(meeting, "split", true).Revision!.Segments.Select(s => (s.StartMs, s.EndMs, s.Text)).ToArray();
        // "First one." ends at its period's DTW time (3.1 s, before the next start); "Second two." starts at the second tone.
        Need(cues.SequenceEqual(new (long?, long?, string)[] { (1900L, 3100L, "First one."), (3900L, 6000L, "Second two.") }),
            "DTW sentence split: " + string.Join("; ", cues.Select(c => $"{c.StartMs}-{c.EndMs} {c.Text}")));
        // Without DTW the token offsets place "Second" before its tone, so no start can move: the rule before M3.3 applies.
        string other = M3TranscriptTests.Meeting(root, "token-sentences");
        var tokenCues = Run(other, "split", false).Revision!.Segments.Select(s => (s.StartMs, s.EndMs, s.Text)).ToArray();
        Need(tokenCues.SequenceEqual(new (long?, long?, string)[] { (0L, 2100L, "First one."), (2100L, 6000L, "Second two.") }),
            "token sentence split: " + string.Join("; ", tokenCues.Select(c => $"{c.StartMs}-{c.EndMs} {c.Text}")));
    }

    // ---------- Codex review docs/114 ----------

    // A 16 kHz WAV of the given length, silent but for one sample (not digital silence), as the M3I fixtures use.
    private static string SilentWave(string meeting, long durationMs)
    {
        string file = Path.Combine(meeting, "audio-16k.wav"); int bytes = checked((int)(durationMs * 32));
        using var writer = new BinaryWriter(File.Create(file));
        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + bytes); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(bytes); writer.Write((short)1); writer.Flush();
        writer.BaseStream.SetLength(44L + bytes);
        return file;
    }

    // One recognition through the production adapter and an existing synthetic CLI behaviour (no ggml header: no DTW).
    private static WhisperRunResult RunBehavior(string meeting, string behavior, long durationMs)
    {
        string wave = SilentWave(meeting, durationMs);
        string model = M3TranscriptTests.Input(meeting, "synthetic-model.bin", behavior);
        var config = new WhisperConfiguration(Path.Combine(AppContext.BaseDirectory, "ProjectEcho.Tests.exe"), model, "zh",
            ModelName: "synthetic review fixture", ModelLicenseAcknowledged: true);
        var result = WhisperTranscriber.RunAsync(new(meeting, Path.GetFileName(meeting), durationMs, wave, M3TranscriptTests.Hash(wave), config, true)).GetAwaiter().GetResult();
        Need(result.Status == "Succeeded" && result.Revision is not null, behavior + " run failed: " + result.Message);
        return result;
    }

    private sealed record ExportedSegment(string Text, decimal? Start, decimal? End, string Joined, int Words);

    private static ExportedSegment[] Segments(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.GetProperty("segments").EnumerateArray().Select(segment =>
        {
            var words = segment.GetProperty("words").EnumerateArray().ToArray();
            decimal? Time(string name) => segment.GetProperty(name).ValueKind == JsonValueKind.Null ? null : segment.GetProperty(name).GetDecimal();
            return new ExportedSegment(segment.GetProperty("text").GetString()!, Time("start"), Time("end"),
                string.Concat(words.Select(word => word.GetProperty("word").GetString())), words.Length);
        }).ToArray();
    }

    private static void Refused(Action action, string reason)
    {
        try { action(); }
        catch (InvalidDataException ex) when (ex.Message == reason) { return; }
        throw new InvalidOperationException("not refused with: " + reason);
    }

    private static void ReviewSrtCheck(string root)
    {
        var json = new WhisperJsonResult(true, "zh",
        [
            new("前句。", 100, 400, Units(("前句。", 100, 400, null))),
            new("零时长独立文字", 1000, 1000, Units(("不匹配词", 900, 1100, null))),
            new("后一段第一句。后一段第二句。", 1000, 2000, Units(("后一段第一句。", 1000, 1600, null), ("后一段第二句。", 1600, 2000, null)))
        ]);
        var cues = CuesOf(json);
        // A token JSON whose segments differ from the SRT in count, text or times gives no word times at all.
        foreach (var other in new[] { cues.Skip(1).ToList(), cues.Select((c, i) => i == 2 ? c with { Text = "不匹配的JSON原文" } : c).ToList(),
            cues.Select((c, i) => i == 2 ? c with { EndMs = 2001 } : c).ToList() })
            Refused(() => WhisperWordTimeline.Build(json, other, false, null, 4000, CancellationToken.None), WhisperWordTimeline.MismatchMessage);
        // Tokens that spell other text: that segment keeps its text and has no words; its zero-length raw time is not written.
        var timeline = WhisperWordTimeline.Build(json, cues, false, null, 4000, CancellationToken.None);
        Need(timeline.Segments[1].Words is null && timeline.WordCount == 3 && timeline.SegmentsWithoutWords == 1 &&
            timeline.Segments[2].Words!.Select(w => (w.StartMs, w.EndMs)).SequenceEqual([(1000L, 1600L), (1600L, 2000L)]), "a segment spelling other text kept words");
        using (var document = JsonDocument.Parse(WhisperWordDocument.Write(timeline, new("m", "r", null, null, "zh", null, false))))
        {
            var root2 = document.RootElement; var middle = root2.GetProperty("segments")[1];
            Need(root2.GetProperty("text").GetString() == "前句。零时长独立文字后一段第一句。后一段第二句。" && middle.GetProperty("text").GetString() == "零时长独立文字" &&
                middle.GetProperty("words").GetArrayLength() == 0 && middle.GetProperty("start").ValueKind == JsonValueKind.Null &&
                root2.GetProperty("projectecho").GetProperty("segmentsWithoutWords").GetInt32() == 1 &&
                root2.GetProperty("projectecho").GetProperty("segmentsWithoutTimes").GetInt32() == 1, "the document lost or changed the original text");
        }
        // Through the adapter, with the runs the M3I tests already use: no words.json for a mismatched JSON, and the export
        // refuses it with the reason; a segment spelling other text is exported with its SRT text and no words.
        foreach (string variant in new[] { "mismatch-count", "mismatch-json" })
        {
            string meeting = M3TranscriptTests.Meeting(root, "review-" + variant);
            var result = RunBehavior(meeting, "synthetic-m3e-timestamp-m3i-" + variant, 4000);
            using var attempt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.AttemptDirectory, "attempt.json")));
            Need(!File.Exists(Path.Combine(result.AttemptDirectory, "words.json")) &&
                attempt.RootElement.GetProperty("wordTimestamps").GetProperty("wordsIssue").GetString()!.Contains("对不上", StringComparison.Ordinal) &&
                result.Message.Contains("对不上", StringComparison.Ordinal), variant + " kept a word list");
            Refused(() => WhisperWordExporter.EnsureAvailable(meeting, result.Revision!.RevisionId), WhisperWordTimeline.MismatchMessage);
        }
        string textMeeting = M3TranscriptTests.Meeting(root, "review-token-text");
        var run = RunBehavior(textMeeting, "synthetic-m3e-timestamp-m3i-token-text", 4000);
        string srtText = string.Concat(run.Revision!.Segments.Select(s => s.Text));
        foreach (bool rebuilt in new[] { false, true })
        {
            if (rebuilt) File.Delete(Path.Combine(run.AttemptDirectory, "words.json"));
            var exported = WhisperWordExporter.Export(textMeeting, run.Revision.RevisionId, Path.Combine(root, $"review-token-text-{rebuilt}.json"));
            var segments = Segments(exported.Path);
            Need(exported.Rebuilt == rebuilt && exported is { Segments: 3, SegmentsWithoutWords: 1 } && segments.Length == 3 &&
                string.Concat(segments.Select(s => s.Text)) == srtText && segments[1] is { Text: "零时长独立文字", Words: 0, Start: null, End: null } &&
                segments.Where(s => s.Words > 0).All(s => s.Joined == s.Text), "token-text export: " + string.Join(" | ", segments.Select(s => $"{s.Text}/{s.Joined}/{s.Start}")));
        }
    }

    private static void ReviewOutsideAudio(string root)
    {
        // The M3I run: a zero-length cue whose only token runs to 5 s in 4 s of audio. It has no words; the next cue keeps its own times.
        string meeting = M3TranscriptTests.Meeting(root, "review-token-outside");
        var run = RunBehavior(meeting, "synthetic-m3e-timestamp-m3i-token-outside", 4000);
        var segments = Segments(WhisperWordExporter.Export(meeting, run.Revision!.RevisionId, Path.Combine(root, "review-token-outside.json")).Path);
        Need(segments[1] is { Words: 0, Start: null, End: null } && segments[2] is { Start: 1.0m, End: 2.0m } &&
            segments[0] is { Start: 0.1m, End: 0.9m }, "a time outside the audio moved later words: " + string.Join(" | ", segments.Select(s => $"{s.Start}-{s.End}")));
        // A recovered cue whose own token stays inside the audio (0.9-3.9 s) keeps that time but does not bound the words after it.
        var json = new WhisperJsonResult(true, "zh",
        [
            new("前句未完", 100, 900, Units(("前句未完", 100, 900, null))),
            new("零时长独立文字", 1000, 1000, Units(("零时长独立文字", 900, 3900, null))),
            new("后一段第一句。后一段第二句。", 1000, 2000, Units(("后一段第一句。", 1000, 1600, null), ("后一段第二句。", 1600, 2000, null)))
        ]);
        var timeline = WhisperWordTimeline.Build(json, CuesOf(json), false, null, 4000, CancellationToken.None);
        Need(timeline.Segments[1].Words!.Single() is { StartMs: 900, EndMs: 3900 } &&
            timeline.Segments[2].Words!.Select(w => (w.StartMs, w.EndMs)).SequenceEqual([(1000L, 1600L), (1600L, 2000L)]), "a recovered cue pushed later words");
        // DTW past the audio (more than 250 ms) falls back to the segment's token times; DTW within 250 ms is cut to the end.
        var dtw = new WhisperJsonResult(true, "en",
        [
            new(" One two", 0, 3000, Units((" One", 0, 1000, 900), (" two", 1000, 3000, 4500))),
            new(" Three", 3000, 3990, Units((" Three", 3000, 3990, 4100)))
        ]);
        var mixed = WhisperWordTimeline.Build(dtw, CuesOf(dtw), true, null, 4000, CancellationToken.None);
        Need(!mixed.Segments[0].Dtw && mixed.Segments[0].Words!.Select(w => (w.StartMs, w.EndMs)).SequenceEqual([(0L, 1000L), (1000L, 3000L)]) &&
            mixed.Segments[1].Dtw && mixed.Segments[1].Words!.Single() is { StartMs: 3000, EndMs: 4000 }, "DTW past the audio was used or the tolerance lost");
        // A DTW time more than a second before its segment is not trusted either.
        var early = new WhisperJsonResult(true, "en", [new(" Late", 5000, 6000, Units((" Late", 5000, 6000, 3900)))]);
        Need(!WhisperWordTimeline.Build(early, CuesOf(early), true, null, 8000, CancellationToken.None).Segments[0].Dtw, "a DTW time far before its segment was used");
        // The M3I end-boundary run: a final cue running 914 ms past the audio, without tokens, has no words and no written end.
        string tail = M3TranscriptTests.Meeting(root, "review-no-tokens");
        var tailRun = RunBehavior(tail, "synthetic-m3e-timestamp-m3i-eof-no-tokens", 4000);
        var tailSegments = Segments(WhisperWordExporter.Export(tail, tailRun.Revision!.RevisionId, Path.Combine(root, "review-no-tokens.json")).Path);
        Need(tailSegments.Length == 2 && tailSegments[1] is { Words: 0, Start: null, End: null } && tailSegments.All(s => s.End is null or <= 4.0m),
            "a segment end past the audio was written: " + string.Join(" | ", tailSegments.Select(s => $"{s.Start}-{s.End}")));
    }

    private static void ReviewOnsetEdges()
    {
        // #3: sound at 0-240 ms and 800-1020 ms, both words ending at 1000 ms (DTW). With no word before, sound at the start
        // is the first word's own: nothing moves and the subtitle starts at 0. After a word it would still be a tail.
        var bursts = Energy(100, (0, 12, -20), (40, 51, -20));
        Need(bursts.FindOnset(0, 1000, afterWord: false) == 0 && bursts.FindOnset(0, 1000) == 800, "first-word onset rule wrong");
        var json = new WhisperJsonResult(true, "en", [new(" One two.", 0, 1200, Units((" One", 0, 400, 1000), (" two.", 400, 1200, 1000)))]);
        var timeline = WhisperWordTimeline.Build(json, CuesOf(json), true, bursts, 2000, CancellationToken.None);
        Need(timeline.Segments[0].Words![0] is { StartMs: 0, StartFromOnset: false }, "the first word skipped the sound at the start");
        var cue = WhisperSentenceSegmenter.Normalize([new("segment-000001", 0, 1200, null, "mixed", "One two.", "approximate")], "unused", 2000, [],
            CancellationToken.None, timeline).Single();
        Need(cue.StartMs == 0 && cue.EndMs == 1200, $"subtitle start moved past the first sound: {cue.StartMs}");
        // A segment that starts a clear silence (240 ms) or more after the word before treats sound at its start the same way.
        var later = new WhisperJsonResult(true, "en", [new(" A", 0, 400, Units((" A", 0, 400, 300))), new(" B C", 1000, 2000, Units((" B", 1000, 1400, 1800), (" C", 1400, 2000, 1800)))]);
        var laterWords = WhisperWordTimeline.Build(later, CuesOf(later), true, Energy(100, (0, 15, -20), (50, 60, -20), (80, 90, -20)), 2000, CancellationToken.None);
        Need(laterWords.Segments[1].Words![0] is { StartMs: 1000, StartFromOnset: false }, "a segment's own first sound was skipped");
        // One that starts closer to the word before (as in the real Chinese sample: word end 16.58 s, segment 16.66 s) still
        // takes sound at its start for that word's tail and moves to the beginning after the silence.
        var close = new WhisperJsonResult(true, "zh", [new("封", 0, 1000, Units(("封", 0, 1000, 900))), new("还能", 1000, 2000, Units(("还", 1000, 1500, 1700), ("能", 1500, 2000, 1900)))]);
        var closeWords = WhisperWordTimeline.Build(close, CuesOf(close), true, Energy(100, (30, 54, -20), (70, 100, -20)), 2000, CancellationToken.None);
        Need(closeWords.Segments[0].Words![0] is { StartMs: 500, StartFromOnset: true } && closeWords.Segments[1].Words![0] is { StartMs: 1300, StartFromOnset: true },
            "the previous word's tail at a segment start was taken as the beginning");
        // #9: one 20 ms click at 980-1000 ms right at the word end is not a beginning (the frames after the end decide);
        // sound that starts there and goes on still is.
        Need(Energy(100, (49, 50, -10)).FindOnset(0, 1000) is null && Energy(100, (49, 50, -10)).FindOnset(0, 1000, afterWord: false) is null,
            "a click at the word end was taken as the onset");
        Need(Energy(100, (49, 70, -10)).FindOnset(0, 1000) == 980, "sound continuing past the word end was missed");
        var click = WhisperWordTimeline.Build(json, CuesOf(json), true, Energy(100, (49, 50, -10)), 2000, CancellationToken.None);
        Need(click.Segments[0].Words![0] is { StartMs: 0, StartFromOnset: false }, "a click moved the word start");
    }

    private static void ReviewByteTokenTimes(string root)
    {
        // 𠀀 split into F0 A0 | 80 80. Bad: the first token runs past the 1.5 s audio and the second overlaps it. Good: in order, inside.
        var method = typeof(TranscriptService).GetMethod("ImportWhisper", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(TranscriptImportRequest), typeof(string), typeof(CancellationToken)], null)!;
        foreach (var (name, from, to, first, second, recovered) in new[]
        {
            ("zero-bad", 1000L, 1000L, (900L, 2300L), (1100L, 1200L), false), ("overrun-bad", 900L, 3000L, (900L, 2300L), (1100L, 1200L), false),
            ("zero-good", 1000L, 1000L, (900L, 1000L), (1000L, 1200L), true), ("overrun-good", 900L, 3000L, (900L, 1000L), (1000L, 1200L), true)
        })
        {
            string meeting = M3TranscriptTests.Meeting(root, "review-byte-" + name);
            string srt = M3TranscriptTests.Input(meeting, "raw.srt", $"1\n{Time(from)} --> {Time(to)}\n𠀀\n");
            string path = Path.Combine(meeting, "raw.json");
            File.WriteAllBytes(path, Json("{\"model\":{\"multilingual\":true},\"transcription\":[{\"offsets\":{\"from\":" + from + ",\"to\":" + to + "},\"text\":\"",
                Encoding.UTF8.GetBytes("𠀀"), "\",\"tokens\":[{\"text\":\"", new byte[] { 0xf0, 0xa0 }, Token(100, first.Item1, first.Item2, -1, 0.5),
                ",{\"text\":\"", new byte[] { 0x80, 0x80 }, Token(101, second.Item1, second.Item2, -1, 0.5), "]}]}"));
            var revision = (TranscriptRevision)method.Invoke(null, [new TranscriptImportRequest(meeting, "byte-" + name, 1500, srt, IsSynthetic: true), path, CancellationToken.None])!;
            var cue = revision.Segments.Single();
            Need(cue.Text == "𠀀" && (recovered ? cue is { StartMs: 900, EndMs: 1200 } : cue is { StartMs: null, EndMs: null, TimestampQuality: "untimed" }) &&
                revision.Warnings.Any(w => w.Contains(recovered ? "恢复为 900–1200" : "无时间待校对", StringComparison.Ordinal)),
                $"{name}: {cue.StartMs}-{cue.EndMs} " + string.Join(" | ", revision.Warnings));
        }
    }

    private static void ReviewEqualBoundary()
    {
        // As in the real CPU + base English run: the second segment starts at 5.74 s and its first word's DTW end is 5.74 s;
        // the word before ended at 4.68 s.
        var json = new WhisperJsonResult(true, "en",
        [
            new(" Everyone.", 0, 5740, Units((" Everyone", 0, 5000, 4680), (".", 5000, 5740, 5600))),
            new(" Our revenue.", 5740, 10320, Units((" Our", 5740, 6000, 5740), (" revenue", 6000, 9000, 6300), (".", 9000, 9100, 6400)))
        ]);
        // Without audio: not 4.68-5.74 (the pause before it), but the evidence of its own segment: 5.74-5.74.
        var rebuilt = WhisperWordTimeline.Build(json, CuesOf(json), true, null, 12000, CancellationToken.None);
        Need(rebuilt.Segments[1].Words![0] is { StartMs: 5740, EndMs: 5740 }, "the pause before a segment went into its first word");
        // With audio the beginning after the word before is still found (speech from 5.64 s): 5.54-5.74. The subtitle keeps 5.74.
        var levels = Energy(600, (0, 234, -20), (282, 330, -20));
        var heard = WhisperWordTimeline.Build(json, CuesOf(json), true, levels, 12000, CancellationToken.None);
        Need(heard.Segments[1].Words![0] is { StartMs: 5540, EndMs: 5740, StartFromOnset: true }, "the audio no longer finds the beginning");
        var cues = WhisperSentenceSegmenter.Normalize(CuesOf(json), "unused", 12000, [], CancellationToken.None, heard);
        Need(cues[1].StartMs == 5740, "a subtitle start moved earlier");
    }

    private static void ReviewNoWords(string root)
    {
        // As M3 before M3B recorded it (whisper-cli -oj): segments without token lists.
        foreach (var (name, json, reason) in new[]
        {
            ("early", "{\"model\":{\"multilingual\":true},\"transcription\":[{\"offsets\":{\"from\":100,\"to\":900},\"text\":\" One.\"}]}",
                "这份字幕来自早期版本的识别，只保存了分段时间，没有词级时间；重新识别后才能导出。"),
            ("unchecked", "{\"model\":{\"multilingual\":true},\"transcription\":[{\"offsets\":{\"from\":100,\"to\":900},\"text\":\" One.\"," +
                "\"tokens\":[{\"id\":100,\"text\":\" Two.\",\"offsets\":{\"from\":100,\"to\":900}}]}]}",
                "这次识别没有可核对的词级时间（token 与文字对不上或时间无效）。"),
            ("missing", "", "找不到这次识别的 token 输出（whisper-output.json），没有词级时间。")
        })
        {
            string meeting = M3TranscriptTests.Meeting(root, "review-no-words-" + name);
            string attempt = Path.Combine(meeting, "transcripts", "asr", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(attempt);
            string srt = Path.Combine(attempt, "whisper-output.srt");
            File.WriteAllText(srt, "1\n00:00:00,100 --> 00:00:00,900\nOne.\n", new UTF8Encoding(false));
            if (json.Length > 0) File.WriteAllText(Path.Combine(attempt, "whisper-output.json"), json, new UTF8Encoding(false));
            var revision = TranscriptService.Import(new(meeting, Path.GetFileName(meeting), 2000, srt, "whisper.cpp（本地，待人工校对）", IsSynthetic: true));
            File.WriteAllText(Path.Combine(attempt, "attempt.json"), JsonSerializer.Serialize(new { schemaVersion = "m3-whisper-attempt-1",
                provider = "whisper.cpp", status = "Succeeded", modelName = "synthetic", revisionId = revision.RevisionId }));
            Refused(() => WhisperWordExporter.EnsureAvailable(meeting, revision.RevisionId), reason);
            Refused(() => WhisperWordExporter.Export(meeting, revision.RevisionId, Path.Combine(root, $"review-no-words-{name}.json")), reason);
            Need(!File.Exists(Path.Combine(root, $"review-no-words-{name}.json")), name + " wrote a file");
        }
    }

    private static void ReviewFilterMatchesNothing(string root)
    {
        string output = Path.Combine(root, "no-match-run");
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "ProjectEcho.Tests.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--output"); start.ArgumentList.Add(output);
        const string filter = "no test is named like this 7f3a";
        start.Environment["PROJECTECHO_TEST_FILTER"] = filter;
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        string standard = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(120_000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("the filtered run did not end"); }
        using var summary = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "results.json")));
        Need(process.ExitCode == 1 && summary.RootElement.GetProperty("filter").GetString() == filter &&
            summary.RootElement.GetProperty("tests").GetArrayLength() == 0 && error.Result.Contains("matched nothing", StringComparison.Ordinal),
            $"a filter that matched nothing passed: exit {process.ExitCode}; {standard} {error.Result}");
    }

    // ---------- Codex re-review in docs/115 ----------

    private sealed record WordTime(string Word, decimal Start, decimal End, decimal? Probability);

    // The export of a run with its saved words.json, then the one rebuilt from the token JSON while words.json is set aside.
    private static (WhisperWordExport Export, WordTime[] Words, string? Preset)[] SavedAndRebuilt(string root, string meeting, WhisperRunResult run, string name)
    {
        string saved = Path.Combine(run.AttemptDirectory, "words.json");
        Need(File.Exists(saved), name + " kept no words.json");
        var result = new List<(WhisperWordExport, WordTime[], string?)>();
        try
        {
            foreach (bool rebuilt in new[] { false, true })
            {
                if (rebuilt) File.Move(saved, saved + ".aside");
                var export = WhisperWordExporter.Export(meeting, run.Revision!.RevisionId, Path.Combine(root, $"{name}-{(rebuilt ? "rebuilt" : "saved")}.json"));
                Need(export.Rebuilt == rebuilt, name + " used the wrong source");
                using var document = JsonDocument.Parse(File.ReadAllBytes(export.Path));
                var words = document.RootElement.GetProperty("segments").EnumerateArray().SelectMany(s => s.GetProperty("words").EnumerateArray())
                    .Select(w => new WordTime(w.GetProperty("word").GetString()!, w.GetProperty("start").GetDecimal(), w.GetProperty("end").GetDecimal(),
                        w.GetProperty("probability").ValueKind == JsonValueKind.Null ? null : w.GetProperty("probability").GetDecimal())).ToArray();
                var preset = document.RootElement.GetProperty("projectecho").GetProperty("dtwPreset");
                result.Add((export, words, preset.ValueKind == JsonValueKind.Null ? null : preset.GetString()));
            }
        }
        finally { if (File.Exists(saved + ".aside")) File.Move(saved + ".aside", saved); }
        return result.ToArray();
    }

    private static string Describe(IEnumerable<WordTime> words) => string.Join("; ", words.Select(w => $"{w.Word} {w.Start}-{w.End} p={w.Probability}"));

    private static void ReviewOwnTimes(string root)
    {
        // #1, as Codex ran it: raw segments 0-9.5 s, 1-2 s and 2.5-3.5 s, every token inside its own segment, no DTW. The
        // subtitles keep the three intervals; the later words keep their own times instead of all becoming 9.5-9.5 s.
        string meeting = M3TranscriptTests.Meeting(root, "review115-overlap");
        var run = Run(meeting, "overlap", false, 12000, (11000, 11100));
        Need(run.Revision!.Segments.Select(s => (s.StartMs, s.EndMs)).SequenceEqual(new (long?, long?)[] { (0, 9500), (1000, 2000), (2500, 3500) }),
            "the overlapping subtitles changed");
        foreach (var (export, words, _) in SavedAndRebuilt(root, meeting, run, "review115-overlap"))
            Need(export.SegmentsWithoutWords == 0 && words.Select(w => (w.Word, w.Start, w.End)).SequenceEqual(
                [(" Long.", 0m, 9.5m), (" Early", 1.0m, 1.5m), (" words.", 1.5m, 2.0m), (" Next.", 2.5m, 3.5m)]), "overlapping segments: " + Describe(words));
        // The same with DTW; a word before that ends up to a second into the next segment still bounds it (DTW may lie that
        // far outside its segment), as the DTW test above shows with " Back".
        var json = new WhisperJsonResult(true, "en",
        [
            new(" Long.", 0, 9500, Units((" Long.", 0, 9500, 9400))),
            new(" Early words.", 1000, 2000, Units((" Early", 1000, 1500, 1400), (" words.", 1500, 2000, 1900))),
            new(" Next.", 2500, 3500, Units((" Next.", 2500, 3500, 3300)))
        ]);
        var timeline = WhisperWordTimeline.Build(json, CuesOf(json), true, null, 12000, CancellationToken.None);
        var times = timeline.Segments.SelectMany(s => s.Words!).Select(w => (w.StartMs, w.EndMs)).ToArray();
        Need(times.SequenceEqual([(0L, 9400L), (1000L, 1400L), (1400L, 1900L), (2500L, 3300L)]), "overlapping DTW segments: " + string.Join("; ", times));
        // #2, as Codex ran it: " Middle" has a zero-length token at 5.0 s and a sound lies in the pause before it (3.0-3.3 s).
        // Without DTW a token's own start is the lower bound: 5.0-5.0 s with the audio as without it.
        string zero = M3TranscriptTests.Meeting(root, "review115-zero-token");
        var zeroRun = Run(zero, "zero-token", false, 6500, (0, 180), (3000, 3300), (5500, 5850));
        foreach (var (export, words, _) in SavedAndRebuilt(root, zero, zeroRun, "review115-zero-token"))
            Need(export.TimeSource == "token-offsets" && words.Select(w => (w.Word, w.Start, w.End)).SequenceEqual(
                [(" First.", 0m, 1.0m), (" Middle", 5.0m, 5.0m), (" last.", 5.5m, 6.0m)]), "a zero-length token took the pause before it: " + Describe(words));
        // With DTW the segment-start contradiction still looks for the beginning after the word before, but at most a second
        // before the segment: a sound 2 s earlier in the pause is not taken, one 0.5 s before the segment is.
        var dtwJson = new WhisperJsonResult(true, "en",
            [new(" First.", 0, 1000, Units((" First.", 0, 1000, 900))), new(" Middle", 5000, 6000, Units((" Middle", 5000, 6000, 5000)))]);
        var pause = WhisperWordTimeline.Build(dtwJson, CuesOf(dtwJson), true, Energy(325, (150, 165, -20)), 6500, CancellationToken.None);
        var near = WhisperWordTimeline.Build(dtwJson, CuesOf(dtwJson), true, Energy(325, (225, 260, -20)), 6500, CancellationToken.None);
        Need(pause.Segments[1].Words![0] is { StartMs: 5000, EndMs: 5000, StartFromOnset: false } &&
            near.Segments[1].Words![0] is { StartMs: 4400, EndMs: 5000, StartFromOnset: true },
            $"DTW look-back: {pause.Segments[1].Words![0].StartMs} / {near.Segments[1].Words![0].StartMs}");
    }

    private static void ReviewRunTimeSource(string root)
    {
        // #3, as Codex ran it: a CLI that returns DTW times the run did not ask for (switch off). The run uses the token
        // times, and so does the list rebuilt from its record: 0.1-0.8 s both, without a DTW preset.
        string unasked = M3TranscriptTests.Meeting(root, "review115-unasked-dtw");
        var run = Run(unasked, "unasked-dtw", false, 2000, (1200, 1350));
        foreach (var (export, words, preset) in SavedAndRebuilt(root, unasked, run, "review115-unasked-dtw"))
            Need(export.TimeSource == "token-offsets" && preset is null && words.Single() is { Start: 0.1m, End: 0.8m },
                $"unasked DTW ({export.Rebuilt}): {export.TimeSource} {preset} " + Describe(words));
        // A record without the word-time block (runs before M3.3) leaves the choice to the JSON: those DTW times are used.
        string record = Path.Combine(run.AttemptDirectory, "attempt.json");
        var node = JsonNode.Parse(File.ReadAllBytes(record))!.AsObject(); node.Remove("wordTimestamps");
        File.WriteAllText(record, node.ToJsonString(), new UTF8Encoding(false));
        var old = WhisperWordExporter.Export(unasked, run.Revision!.RevisionId, Path.Combine(root, "review115-unasked-dtw-old-record.json"));
        var oldWords = Segments(old.Path);
        Need(old is { Rebuilt: true, TimeSource: "dtw" } && oldWords.Single() is { Start: 0m, End: 0.6m }, "a record without the block did not leave the choice to the JSON");
        // DTW asked for, but its only time lies far past the segment: token times, and neither list names a DTW preset.
        string invalid = M3TranscriptTests.Meeting(root, "review115-invalid-dtw");
        var invalidRun = Run(invalid, "invalid-dtw", true, 2000, (1200, 1350));
        foreach (var (export, words, preset) in SavedAndRebuilt(root, invalid, invalidRun, "review115-invalid-dtw"))
            Need(export.TimeSource == "token-offsets" && preset is null && words.Single() is { Start: 0.1m, End: 0.8m },
                $"rejected DTW ({export.Rebuilt}): {export.TimeSource} {preset} " + Describe(words));
    }

    private static void ReviewProbability(string root)
    {
        // #4, as Codex ran it: a token probability of 1e30 (valid JSON, but no probability). The run succeeds with its subtitle
        // and word list; that word has no probability, the other keeps its own, saved and rebuilt alike.
        string meeting = M3TranscriptTests.Meeting(root, "review115-bad-probability");
        var run = Run(meeting, "bad-probability", true, 2000, (1200, 1350));
        using (var attempt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(run.AttemptDirectory, "attempt.json"))))
            Need(attempt.RootElement.GetProperty("status").GetString() == "Succeeded" &&
                attempt.RootElement.GetProperty("revisionId").GetString() == run.Revision!.RevisionId &&
                attempt.RootElement.GetProperty("wordTimestamps").GetProperty("wordsIssue").ValueKind == JsonValueKind.Null, "the run was not recorded as it ended");
        foreach (var (export, words, _) in SavedAndRebuilt(root, meeting, run, "review115-bad-probability"))
            Need(words.Select(w => (w.Word, w.Start, w.End, w.Probability)).SequenceEqual(new (string, decimal, decimal, decimal?)[]
                { (" Valid", 0m, 0.4m, null), (" words.", 0.4m, 0.88m, 0.75m) }), $"impossible probability ({export.Rebuilt}): " + Describe(words));
        // Token JSON: only 0 to 1 counts; a word with one token outside it has no probability, a joined character needs all of its tokens'.
        byte[] json = Json("{\"model\":{\"multilingual\":true},\"transcription\":[{\"offsets\":{\"from\":0,\"to\":1000},\"text\":\"",
            Encoding.UTF8.GetBytes(" a b c𠀀"), "\",\"tokens\":[",
            "{\"text\":\" a", Token(100, 0, 200, -1, -0.1), ",{\"text\":\" b", Token(101, 200, 400, -1, 1.5), ",{\"text\":\" c", Token(102, 400, 600, -1, 1.0), ",",
            "{\"text\":\"", new byte[] { 0xf0, 0xa0 }, Token(103, 600, 800, -1, 0.5), ",{\"text\":\"", new byte[] { 0x80, 0x80 }, Token(104, 800, 1000, -1, 7.0), "]}]}");
        var parsed = WhisperTokenJson.Parse(json, CancellationToken.None);
        var units = parsed.Segments.Single().Units!;
        Need(units.Select(u => u.ProbabilityCount).SequenceEqual([0, 0, 1, 1]), "probabilities outside 0-1 were counted");
        var timeline = WhisperWordTimeline.Build(parsed, CuesOf(parsed), false, null, 2000, CancellationToken.None);
        Need(timeline.Segments[0].Words!.Select(w => w.Probability).SequenceEqual(new double?[] { null, null, 1.0, null }),
            "word probabilities: " + string.Join(", ", timeline.Segments[0].Words!.Select(w => $"{w.Text}={w.Probability}")));
        // And the document never writes one outside 0-1, whatever reaches it.
        var odd = new WhisperJsonResult(true, "en", [new(" odd", 0, 1000, [new WhisperTokenUnit(" odd", 4, 0, 1000, null, 3.0, 1)])]);
        using (var document = JsonDocument.Parse(WhisperWordDocument.Write(WhisperWordTimeline.Build(odd, CuesOf(odd), false, null, 2000, CancellationToken.None),
            new("m", "r", null, null, "en", null, false))))
            Need(document.RootElement.GetProperty("segments")[0].GetProperty("words")[0].GetProperty("probability").ValueKind == JsonValueKind.Null,
                "a probability outside 0-1 was written");
    }

    private static void ReviewOnsetEnds()
    {
        // #7: a 20 ms click in the last frame of 1 s of audio is no beginning, after a word or not; the word and its subtitle keep 0.
        var click = Energy(50, (49, 50, -10));
        Need(click.FindOnset(0, 1000) is null && click.FindOnset(0, 1000, afterWord: false) is null, "a click at the end of the audio was taken as the onset");
        var json = new WhisperJsonResult(true, "en", [new(" One.", 0, 1000, Units((" One.", 0, 1000, 1000)))]);
        var timeline = WhisperWordTimeline.Build(json, CuesOf(json), true, click, 1000, CancellationToken.None);
        var cue = WhisperSentenceSegmenter.Normalize(CuesOf(json), "unused", 1000, [], CancellationToken.None, timeline).Single();
        Need(timeline.Segments[0].Words![0] is { StartMs: 0, StartFromOnset: false } && cue.StartMs == 0, $"a click at the end of the audio moved the start to {cue.StartMs}");
        // Three loud frames at the very end are still a beginning.
        Need(Energy(50, (47, 50, -10)).FindOnset(0, 1000) == 940, "a sound filling the last three frames was missed");
        // #8, kept and now stated in docs/113: with no word before, the time before the range counts as silence. 180 ms of
        // silence at the start of the file, then speech: the start moves to 80 ms. After a word the same 180 ms is a gap
        // inside speech and nothing moves.
        var lead = Energy(60, (9, 30, -20));
        Need(lead.FindOnset(0, 1000, afterWord: false) == 180 && lead.FindOnset(0, 1000) is null, "the first-word silence rule changed");
        Need(WhisperWordTimeline.Build(json, CuesOf(json), true, lead, 1200, CancellationToken.None).Segments[0].Words![0] is { StartMs: 80, StartFromOnset: true },
            "the first word did not start 100 ms before the sound after a short leading silence");
    }

    // ---------- Codex review of s6 (docs/115) ----------

    private static void ReviewOnsetAtBound(string root)
    {
        // #1, as Codex ran it: " Spoken" ends (DTW) at 5.0 s, where its segment starts, so its beginning is looked for from
        // 4.0 s (a second back). Sound from 4.08 s or 4.10 s: the 100 ms kept before it is cut at 4.0 s, and the word starts
        // there instead of falling back to 5.0-5.0 s; sound from 4.12 s: 4.02 s. The rebuilt list has no audio: 5.0-5.0 s.
        foreach (var (sound, start) in new[] { (4080, 4.0m), (4100, 4.0m), (4120, 4.02m) })
        {
            string name = $"review115-s6-onset-{sound}", meeting = M3TranscriptTests.Meeting(root, name);
            var run = Run(meeting, "onset-bound", true, 6500, (300, 650), (sound, sound + 600));
            foreach (var (export, words, _) in SavedAndRebuilt(root, meeting, run, name))
                Need(export.TimeSource == "dtw" && words.Single(w => w.Word == " Spoken") is var spoken &&
                    spoken.Start == (export.Rebuilt ? 5.0m : start) && spoken.End == 5.0m, $"sound at {sound} ms ({export.Rebuilt}): " + Describe(words));
            Need(run.Revision!.Segments[^1].StartMs == 5000, "a word start before its segment moved the subtitle");
        }
    }

    private static void ReviewOverlapEnds(string root)
    {
        // #2, as Codex ran it: " Long." ends at 9.5 s, and the next raw segment (1-11 s) begins with " Measured", whose token
        // runs from 1.0 s to 9.49, 9.50 or 9.51 s. It keeps its own start, 1.0 s, in all three, saved and rebuilt alike; the
        // last two were 9.50-9.50 and 9.50-9.51 s.
        foreach (long end in new long[] { 9490, 9500, 9510 })
        {
            string name = $"review115-s6-overlap-{end}", meeting = M3TranscriptTests.Meeting(root, name);
            var run = Run(meeting, $"overlap-{end}", false, 12000, (11400, 11800));
            foreach (var (export, words, _) in SavedAndRebuilt(root, meeting, run, name))
                Need(export.SegmentsWithoutWords == 0 && words.Select(w => (w.Word, w.Start, w.End)).SequenceEqual(
                    [(" Long.", 0m, 9.5m), (" Measured", 1.0m, end / 1000m), (" word.", 9.6m, 10.6m)]), $"overlap to {end} ms ({export.Rebuilt}): " + Describe(words));
        }
        // With DTW the first word has no start of its own: after the overlapping segment it starts at its segment's start, as
        // the first word of a run does, whether its DTW end is before, at or after the end of the word before.
        foreach (long end in new long[] { 9490, 9500, 9510 })
        {
            var json = new WhisperJsonResult(true, "en",
            [
                new(" Long.", 0, 9500, Units((" Long.", 0, 9500, 9500))),
                new(" Measured word.", 1000, 11000, Units((" Measured", 1000, 9000, end), (" word.", 9600, 10600, 10600)))
            ]);
            var words = WhisperWordTimeline.Build(json, CuesOf(json), true, null, 12000, CancellationToken.None).Segments[1].Words!;
            Need(words.Select(w => (w.StartMs, w.EndMs)).SequenceEqual([(1000L, end), (end, 10600L)]),
                $"DTW overlap to {end} ms: " + string.Join("; ", words.Select(w => $"{w.StartMs}-{w.EndMs}")));
        }
    }

    private static void ReviewTokenFields(string root)
    {
        // #3, as Codex ran it: the middle segment's only token has "from": null. Like a missing "from", that leaves only this
        // segment without words: the run keeps its word list, and the export has the other segments' three words.
        foreach (string kind in new[] { "null", "missing" })
        {
            string name = "review115-s6-offset-" + kind, meeting = M3TranscriptTests.Meeting(root, name);
            var run = Run(meeting, "offset-" + kind, false, 4000, (3200, 3500));
            using (var attempt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(run.AttemptDirectory, "attempt.json"))))
                Need(attempt.RootElement.GetProperty("wordTimestamps").GetProperty("wordsIssue").ValueKind == JsonValueKind.Null,
                    $"from {kind}: the run reported a word issue");
            Need(run.Revision!.Segments.Select(s => (s.StartMs, s.EndMs)).SequenceEqual(new (long?, long?)[] { (0, 1000), (1000, 2000), (2000, 3000) }),
                $"from {kind}: the subtitles changed");
            foreach (var (export, words, _) in SavedAndRebuilt(root, meeting, run, name))
                Need(export is { Segments: 3, SegmentsWithoutWords: 1, Words: 3 } && words.Select(w => (w.Word, w.Start, w.End)).SequenceEqual(
                    [(" Good.", 0m, 0.9m), (" Good", 2.0m, 2.4m), (" again.", 2.4m, 2.8m)]), $"from {kind} ({export.Rebuilt}): " + Describe(words));
        }
        // In the reader itself: an id or offset that is null or of another type drops that token's segment, never the file.
        foreach (string token in new[]
        {
            "{\"id\":null,\"text\":\" b\",\"offsets\":{\"from\":1000,\"to\":2000}}", "{\"id\":\"101\",\"text\":\" b\",\"offsets\":{\"from\":1000,\"to\":2000}}",
            "{\"id\":101,\"text\":\" b\",\"offsets\":{\"from\":1000,\"to\":null}}", "{\"id\":101,\"text\":\" b\",\"offsets\":{\"from\":\"1000\",\"to\":2000}}",
            "{\"id\":101,\"text\":\" b\",\"offsets\":{\"from\":1000.5,\"to\":2000}}", "{\"id\":101,\"text\":\" b\",\"offsets\":null}"
        })
        {
            var parsed = WhisperTokenJson.Parse(Encoding.UTF8.GetBytes("{\"model\":{\"multilingual\":true},\"transcription\":[" +
                "{\"offsets\":{\"from\":0,\"to\":1000},\"text\":\" a\",\"tokens\":[{\"id\":100,\"text\":\" a\",\"offsets\":{\"from\":0,\"to\":1000}}]}," +
                "{\"offsets\":{\"from\":1000,\"to\":2000},\"text\":\" b\",\"tokens\":[" + token + "]}]}"), CancellationToken.None);
            Need(parsed.Segments.Count == 2 && parsed.Segments[0].Units is { Count: 1 } && parsed.Segments[1].Units is null, "a malformed token field: " + token);
        }
        // A segment's own times stay required: without them the file cannot be checked against the SRT and is not read.
        Refused(() => WhisperTokenJson.Parse(Encoding.UTF8.GetBytes("{\"model\":{\"multilingual\":true},\"transcription\":[" +
            "{\"offsets\":{\"from\":null,\"to\":1000},\"text\":\" a\",\"tokens\":[]}]}"), CancellationToken.None), "Whisper JSON 分段缺少时间。");
    }

    private static void Need(bool condition, string message) => M3TranscriptTests.Need(condition, message);
}

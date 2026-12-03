using System.Buffers.Binary;
using System.Reflection;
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

    internal static int WriteFixture(string output, string behavior, string[] args)
    {
        int dtwIndex = Array.IndexOf(args, "-dtw");
        bool dtw = dtwIndex >= 0;
        if (dtw && (dtwIndex + 1 >= args.Length || args[dtwIndex + 1] != "base" || !args.Contains("-nfa"))) return 95;
        string variant = behavior["synthetic-m33-".Length..];
        var segments = variant == "split"
            ? new[] { (0L, 6000L, " First one. Second two.", new[] { (" First", 0L, 1000L, 250), (" one", 1000L, 2000L, 290), (".", 2000L, 2100L, 310),
                (" Second", 2100L, 4000L, 470), (" two", 4000L, 5000L, 530), (".", 5000L, 5100L, 540) }) }
            : new[]
            {
                (0L, 3500L, " Hello world.", new[] { (" Hello", 0L, 1500L, 250), (" world", 1500L, 3000L, 290), (".", 3000L, 3100L, 300) }),
                (3500L, 6000L, " Second part.", new[] { (" Second", 3500L, 4500L, 470), (" part", 4500L, 5500L, 530), (".", 5500L, 5600L, 545) })
            };
        var srt = new StringBuilder();
        for (int i = 0; i < segments.Length; i++) srt.Append($"{i + 1}\n{Time(segments[i].Item1)} --> {Time(segments[i].Item2)}\n{segments[i].Item3.Trim()}\n\n");
        File.WriteAllText(output + ".srt", srt.ToString(), new UTF8Encoding(false));
        File.WriteAllText(output + ".txt", string.Join('\n', segments.Select(s => s.Item3.Trim())), new UTF8Encoding(false));
        int id = 1000;
        string json = JsonSerializer.Serialize(new
        {
            model = new { multilingual = true }, result = new { language = "en" },
            transcription = segments.Select(s => new
            {
                offsets = new { from = s.Item1, to = s.Item2 }, text = s.Item3,
                tokens = new object[] { new { id = 50364, text = "[_BEG_]", offsets = new { from = s.Item1, to = s.Item1 }, p = 0.5, t_dtw = -1 } }
                    .Concat(s.Item4.Select(t => (object)new { id = t.Item1 == "." ? 13 : id++, text = t.Item1, offsets = new { from = t.Item2, to = t.Item3 },
                        p = 0.75, t_dtw = dtw ? t.Item4 : -1 }))
            })
        });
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
        var timeline = WhisperWordTimeline.Build(json, true, null, 20000, CancellationToken.None);
        var words = timeline.Segments.Where(s => s.Words is not null).SelectMany(s => s.Words!).ToArray();
        Need(words.Select(w => (w.Text, w.StartMs, w.EndMs)).SequenceEqual(
            [(" Good", 0L, 3280L), (" morning,", 3280L, 3620L), (" all.", 3620L, 4620L), (" Next", 9500L, 12040L), (" Back", 12040L, 12040L)]),
            "DTW words: " + string.Join("; ", words.Select(w => $"{w.Text} {w.StartMs}-{w.EndMs}")));
        Need(words[1].PunctuationEndMs == 4000 && words[2].PunctuationEndMs == 5220 && words[0].PunctuationEndMs == 3280, "punctuation time lost");
        Need(timeline.TimeSource == "dtw" && timeline.SegmentsWithoutWords == 1 && timeline.WordCount == 5 && !timeline.OnsetFromAudio, "timeline summary wrong");
        // Without DTW, or with a word missing its DTW time, the raw token offsets time that segment.
        var offsets = WhisperWordTimeline.Build(json, false, null, 20000, CancellationToken.None);
        Need(offsets.Segments[0].Words!.Select(w => (w.StartMs, w.EndMs)).SequenceEqual([(0L, 890L), (890L, 2450L), (3140L, 4680L)]) &&
            offsets.TimeSource == "token-offsets", "token offset words wrong");
        var mixed = WhisperWordTimeline.Build(json with { Segments = [json.Segments[0], new(" Odd", 9500, 12000, Units((" Odd", 9500, 10000, null)))] },
            true, null, 20000, CancellationToken.None);
        Need(mixed.TimeSource == "mixed" && mixed.SegmentsWithoutDtw == 1 && mixed.Segments[1].Words![0] is { StartMs: 9500, EndMs: 10000 }, "mixed timeline wrong");
        // Times never pass the audio.
        var clamped = WhisperWordTimeline.Build(json, true, null, 4000, CancellationToken.None).Segments[0].Words!;
        Need(clamped.All(w => w.EndMs <= 4000 && w.StartMs <= w.EndMs), "times passed the audio end");
    }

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
        var words = WhisperWordTimeline.Build(json, true, Energy(500, (150, 190, -20)), 10000, CancellationToken.None).Segments[0].Words!;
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

    // 6 s: silence 0-2 s, tone 2-3 s, silence 3-4 s, tone 4-5.5 s, silence.
    private static string Wave(string meeting)
    {
        string file = Path.Combine(meeting, "audio-16k.wav");
        using var writer = new BinaryWriter(File.Create(file));
        const int rate = 16000, samples = rate * 6;
        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(samples * 2 + 36); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(samples * 2);
        for (int i = 0; i < samples; i++)
        {
            double t = i / (double)rate;
            bool tone = t is >= 2 and < 3 || t is >= 4 and < 5.5;
            writer.Write(tone ? (short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 8000) : (short)0);
        }
        return file;
    }

    private static WhisperRunResult Run(string meeting, string variant, bool wordTimes)
    {
        string wave = Wave(meeting);
        var config = new WhisperConfiguration(Path.Combine(AppContext.BaseDirectory, "ProjectEcho.Tests.exe"), Model(meeting, variant),
            "en", ModelName: "ggml-base-synthetic", ModelLicenseAcknowledged: true, WordTimestamps: wordTimes);
        var result = WhisperTranscriber.RunAsync(new(meeting, Path.GetFileName(meeting), 6000, wave, M3TranscriptTests.Hash(wave), config, true)).GetAwaiter().GetResult();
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

    private static void Need(bool condition, string message) => M3TranscriptTests.Need(condition, message);
}

using System.Text.Json;
using NAudio.Wave;
using ProjectEcho.Core.Transcription;
using ProjectEcho.Export;

/// <summary>
/// M3.3 opt-in real-run probe: an existing public or synthetic speech file goes through the production path (audio import,
/// 16 kHz preparation, WhisperTranscriber, word-level export). No capture, no microphone; everything stays in the output folder.
/// </summary>
internal static class M33WordTimeProbe
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 7 || args[0] != "--m33-word-time-probe" || args[5] is not ("on" or "off"))
        {
            Console.Error.WriteLine("Usage: --m33-word-time-probe <whisper-cli.exe> <model.bin> <sample.wav> <auto|zh|en> <on|off> <new-output-directory>");
            return 2;
        }
        string executable = Path.GetFullPath(args[1]), model = Path.GetFullPath(args[2]), sample = Path.GetFullPath(args[3]);
        string language = args[4], output = Path.GetFullPath(args[6]);
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any()) throw new IOException("Output directory is not empty.");
        Directory.CreateDirectory(output);
        var hardware = executable.Contains("vulkan", StringComparison.OrdinalIgnoreCase) ? LocalTranscriptionHardware.Vulkan : LocalTranscriptionHardware.Cpu;
        var config = new WhisperConfiguration(executable, model, language, Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
            Path.GetFileNameWithoutExtension(model), null, true, hardware, 0, null, WordTimestamps: args[5] == "on");
        var imported = AudioImportService.Import(sample, Path.Combine(output, "recordings"));
        string meeting = imported.MeetingDirectory;
        long durationMs = checked((long)Math.Round(imported.Mix.FrameCount * 1000d / imported.Mix.SampleRate));
        string inputs = Path.Combine(meeting, "transcripts", "asr-inputs");
        var prepared = AsrAudioPreparation.Prepare(imported.Mix.WavePath, imported.Mix.WaveSha256, inputs);
        float[] levels = Levels(prepared.Path);
        WhisperRunResult result;
        try { result = await WhisperTranscriber.RunAsync(new(meeting, Path.GetFileName(meeting), durationMs, prepared.Path, prepared.Sha256, config)); }
        finally { AsrAudioPreparation.Release(inputs, prepared); }
        var lines = new List<string> { $"{result.Status} {result.ElapsedMilliseconds} ms; duration {durationMs} ms; {hardware}; word times {args[5]}", result.Message };
        using (var attempt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.AttemptDirectory, "attempt.json"))))
            if (attempt.RootElement.TryGetProperty("wordTimestamps", out var block)) lines.Add("wordTimestamps " + block.GetRawText().Replace("\r", "").Replace("\n", " "));
        if (result.Revision is { } revision)
        {
            foreach (var cue in revision.Segments)
                lines.Add($"CUE {Seconds(cue.StartMs)}-{Seconds(cue.EndMs)}  before {Level(levels, cue.StartMs - 300, cue.StartMs),6:F1} dB  after {Level(levels, cue.StartMs, cue.StartMs + 300),6:F1} dB  {cue.Text}");
            // The export as saved with the audio, then as rebuilt from the run's output alone (words.json set aside for it).
            foreach (bool rebuild in new[] { false, true })
            {
                string saved = Path.Combine(result.AttemptDirectory, WhisperWordExporter.WordsFileName), aside = saved + ".probe-aside";
                if (rebuild && File.Exists(saved)) File.Move(saved, aside);
                try
                {
                    string export = Path.Combine(output, rebuild ? "words-rebuilt.json" : "words-export.json");
                    var exported = WhisperWordExporter.Export(meeting, revision.RevisionId, export);
                    lines.Add($"{(rebuild ? "REBUILT" : "EXPORT")} {exported.TimeSource} onset={exported.SpeechOnsetFromAudio} words={exported.Words} " +
                        $"rebuilt={exported.Rebuilt} segmentsWithoutWords={exported.SegmentsWithoutWords}");
                    using var words = JsonDocument.Parse(File.ReadAllBytes(export));
                    foreach (var segment in words.RootElement.GetProperty("segments").EnumerateArray())
                    {
                        lines.Add($"SEG {Seconds(segment.GetProperty("start"))}-{Seconds(segment.GetProperty("end"))} {segment.GetProperty("text").GetString()}");
                        foreach (var word in segment.GetProperty("words").EnumerateArray())
                        {
                            long start = (long)(word.GetProperty("start").GetDecimal() * 1000), end = (long)(word.GetProperty("end").GetDecimal() * 1000);
                            lines.Add($"   {start / 1000d,7:F2}-{end / 1000d,7:F2}  {Level(levels, start, end),6:F1} dB  {word.GetProperty("word").GetString()}");
                        }
                    }
                }
                finally { if (rebuild && File.Exists(aside)) File.Move(aside, saved); }
            }
        }
        File.WriteAllLines(Path.Combine(output, "probe-report.txt"), lines);
        foreach (string line in lines) Console.WriteLine(line);
        return result.Status == "Succeeded" ? 0 : 1;
    }

    private static string Seconds(long? milliseconds) => milliseconds is long ms ? (ms / 1000d).ToString("F2").PadLeft(7) : "  -    ";

    private static string Seconds(JsonElement value) => value.ValueKind == JsonValueKind.Null ? "null" : value.GetDecimal().ToString("F2");

    // Mean level of 20 ms frames in [start, end), dBFS.
    private static double Level(float[] levels, long? startMs, long? endMs)
    {
        if (startMs is not long start || endMs is not long end) return double.NaN;
        int first = (int)Math.Max(0, start / 20), last = (int)Math.Min(levels.Length, Math.Max(first + 1, end / 20));
        return first >= last ? double.NaN : levels[first..last].Average();
    }

    private static float[] Levels(string wave)
    {
        using var reader = new WaveFileReader(wave);
        var samples = new byte[reader.Length]; reader.ReadExactly(samples);
        var builder = new SpeechEnergy.Builder(samples.Length); builder.Add(samples);
        var energy = builder.Complete();
        return Enumerable.Range(0, energy.FrameCount).Select(energy.Level).ToArray();
    }
}

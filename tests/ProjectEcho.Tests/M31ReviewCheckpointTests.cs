using System.Text.Json.Nodes;
using NAudio.Wave;
using ProjectEcho.Capture.Windows;
using ProjectEcho.Export;

internal static partial class M31ReviewTests
{
    private static void OriginalV1Writer(string output)
    {
        // Metadata produced by the published M3P writer. Recreate only its zero-filled PCM.
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "M1v1");
        string source = Path.Combine(output, "v1-writer"), journal = Path.Combine(source, "journal");
        Directory.CreateDirectory(journal);
        File.Copy(Path.Combine(fixture, "meeting.json"), Path.Combine(source, "meeting.json"));
        File.Copy(Path.Combine(fixture, "capture-index.fixture"), Path.Combine(journal, "capture-index.jsonl"));
        File.WriteAllBytes(Path.Combine(journal, "events.jsonl"), []);
        foreach (var track in new[] { "remote", "mic" })
        {
            string tracks = Path.Combine(source, "sources", track);
            Directory.CreateDirectory(tracks);
            foreach (int segment in new[] { 1, 2 })
            {
                using var wave = new WaveFileWriter(Path.Combine(tracks, $"{track}-{segment}-000001.wav"), new WaveFormat(8000, 16, 1));
                if (track != "mic" || segment != 2) wave.Write(new byte[160]);
            }
        }
        var read = M1Recovery.Read(source);
        if (read.Issues.Count != 0 || read.Capture.Tracks.Count != 4 || read.Capture.Tracks.Sum(t => t.FrameCount) != 240 ||
            read.Capture.Duration100ns != 200000 || !M1FailureProbes.CheckWatermarks(source, read).Pass)
            throw new InvalidDataException("Unexpected legacy writer readback: " + string.Join(", ", read.Issues));
        File.Delete(Path.Combine(source, "meeting.json")); // Simulate a previous release stopped after its checkpoint.
        var recovered = M1Recovery.RecoverTo(source, Path.Combine(output, "v1-copy"));
        var mix = M2ExportService.RenderMeeting(recovered.SessionDirectory, encoder: null);
        if (mix.DurationUs != 20000 || mix.SourceStorageComplete) throw new InvalidDataException("Legacy recovery mix changed.");
    }

    private static void CheckpointVersions(string output, bool large = false)
    {
        var folder = Path.Combine(output, "checkpoint-versions");
        const ulong epoch = 100000000;
        const int count = 248000;
        using (var store = new M1Storage(folder, epoch, DateTimeOffset.UtcNow, "journal", true))
        {
            store.AddSegment("remote-1", "remote", new WaveFormat(8000, 16, 1));
            store.WritePacket("remote-1", new byte[count * 2], new(0, count, count, 0, epoch, 0, true));
            store.Checkpoint();
            store.WriteBoundary("remote-1", "stop", "stop", epoch + 310000000, count, 0, null);
            store.Finish(310000000, true, []);
        }
        string index = Path.Combine(folder, "journal", "capture-index.jsonl");
        var rows = File.ReadAllLines(index).Select(line => JsonNode.Parse(line)!["data"]!.DeepClone()).ToList();
        if (!large && (rows[0]["storageVersion"]!.ToString() != "m1-recording-2" || rows[^1]["chunks"]!.AsArray().Count != 0))
            throw new InvalidDataException("A checkpoint repeated unchanged chunks.");
        void Verify()
        {
            var result = M1Recovery.Read(folder);
            if (!M1FailureProbes.CheckWatermarks(folder, result).Pass)
                throw new InvalidDataException("Crash probe disagreed with the committed chunk watermarks.");
            if (!result.IsCleanEnd || result.Capture.Tracks.Sum(t => t.FrameCount) != count)
                throw new InvalidDataException("Checkpoint lost stored frames: " + string.Join(", ", result.Issues));
        }
        Verify();
        if (!large)
        {
            var damaged = rows.Select(n => n.DeepClone()).ToArray();
            var watermark = damaged.First(n => n["type"]!.ToString() == "checkpoint" && n["chunks"]!.AsArray().Count > 0);
            watermark["chunks"] = new JsonArray();
            using (var file = File.Create(index))
                for (int i = 0; i < damaged.Length; i++) M1Storage.WriteLine(file, i, damaged[i], true);
            if (M1Recovery.Read(folder).IsCleanEnd) throw new InvalidDataException("Delta checkpoint lost a changed chunk.");
        }
        var watermarks = new Dictionary<string, JsonNode>();
        rows[0]["storageVersion"] = "m1-recording-1";
        using (var file = File.Create(index))
        {
            long sequence = 0;
            foreach (var data in rows)
            {
                if (data["type"]!.ToString() == "checkpoint")
                {
                    foreach (var entry in data["chunks"]!.AsArray())
                        watermarks[entry!["chunkId"]!.ToString()] = entry;
                    data["chunks"] = new JsonArray(watermarks.Values.Select(n => n.DeepClone()).ToArray());
                }
                M1Storage.WriteLine(file, sequence++, data, true);
            }
            if (large)
            {
                // Valid JSON whitespace outside the hashed data token. Exercise an actual >2 GiB
                // legacy file without fabricating eight hours of capture or exceeding the line limit.
                var padding = new byte[900 * 1024]; Array.Fill(padding, (byte)' ');
                while (file.Position <= 2L * 1024 * 1024 * 1024)
                {
                    file.Write(padding);
                    rows[^1]["coveredThroughSequence"] = sequence - 1;
                    M1Storage.WriteLine(file, sequence++, rows[^1], true);
                }
                var path = Path.Combine(folder, "meeting.json");
                var manifest = JsonNode.Parse(File.ReadAllText(path))!;
                manifest["finalCheckpointSequence"] = sequence - 1;
                File.WriteAllText(path, manifest.ToJsonString());
            }
        }
        Verify();
        var mixed = M2ExportService.RenderMeeting(folder, encoder: null);
        if (mixed.DurationUs != 31000000 || !mixed.SourceStorageComplete) throw new InvalidDataException("Legacy mix changed.");
        if (large) return;
        // Earlier elapsed-time meetings predate the optional pause mapping fields.
        rows[0].AsObject().Remove("timelinePolicy");
        foreach (var row in rows.Where(n => n["type"]!.ToString() == "segment")) row.AsObject().Remove("excludedPause100ns");
        using (var file = File.Create(index))
            for (int i = 0; i < rows.Count; i++) M1Storage.WriteLine(file, i, rows[i], true);
        Verify();
        rows[^1]["chunks"] = new JsonArray();
        using (var file = File.Create(index))
            for (int i = 0; i < rows.Count; i++) M1Storage.WriteLine(file, i, rows[i], true);
        if (M1Recovery.Read(folder).IsCleanEnd) throw new InvalidDataException("Legacy checkpoints incorrectly inherited missing chunks.");
    }
}

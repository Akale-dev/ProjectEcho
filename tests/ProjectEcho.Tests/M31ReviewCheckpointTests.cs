using System.Text.Json.Nodes;
using NAudio.Wave;
using ProjectEcho.Capture.Windows;
using ProjectEcho.Export;

internal static partial class M31ReviewTests
{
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
        rows[^1]["chunks"] = new JsonArray();
        using (var file = File.Create(index))
            for (int i = 0; i < rows.Count; i++) M1Storage.WriteLine(file, i, rows[i], true);
        if (M1Recovery.Read(folder).IsCleanEnd) throw new InvalidDataException("Legacy checkpoints incorrectly inherited missing chunks.");
    }
}

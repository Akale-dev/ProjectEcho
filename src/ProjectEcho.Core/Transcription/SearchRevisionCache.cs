namespace ProjectEcho.Core.Transcription;

/// <summary>Verified immutable revisions reused only by search. Both files are checked on every lookup.</summary>
internal static class SearchRevisionCache
{
    private sealed record Entry(LocalFileStamp Json, LocalFileStamp Source, TranscriptRevision Revision);
    private static readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private const long MaximumJsonBytes = 64L * 1024 * 1024;
    private static long retainedBytes;

    internal static TranscriptRevision? Find(string meeting, string path, LocalFileStamp? json)
    {
        if (json is null) return null;
        Entry? entry;
        lock (entries) entries.TryGetValue(path, out entry);
        if (entry is null || entry.Json != json) return null;
        using var source = TranscriptFiles.ReadLock(TranscriptFiles.Inside(meeting, entry.Revision.OriginalFile));
        return LocalFileStamp.Read(source) == entry.Source ? entry.Revision : null;
    }

    internal static void Remember(string path, LocalFileStamp? json, LocalFileStamp? source, TranscriptRevision revision)
    {
        if (json is not { } metadata || source is not { } original || metadata.Size > MaximumJsonBytes) return;
        lock (entries)
        {
            if (entries.Remove(path, out var old)) retainedBytes -= old.Json.Size;
            if (entries.Count >= 1024 || retainedBytes + metadata.Size > MaximumJsonBytes)
            { entries.Clear(); retainedBytes = 0; }
            entries.Add(path, new(metadata, original, revision));
            retainedBytes += metadata.Size;
        }
    }
}

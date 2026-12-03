using System.Buffers.Binary;

namespace ProjectEcho.Core.Transcription;

/// <summary>
/// Names the whisper.cpp DTW alignment-head preset of a ggml model from its header (M3.3). Only the exact official
/// architectures are recognized; a distilled, custom or unreadable model gets no preset, and recognition then runs
/// without DTW instead of guessing alignment heads that may not exist in the model.
/// </summary>
internal static class WhisperModelPreset
{
    private const uint Magic = 0x67676d6c; // "ggml", little-endian

    private sealed record Shape(int AudioState, int AudioHead, int AudioLayer, int TextState, int TextHead, int TextLayer, int Mels, string Name);

    // whisper.cpp model hyperparameters; the vocabulary size tells multilingual (51865, large-v3: 51866) from English-only (51864).
    private static readonly Shape[] Shapes =
    [
        new(384, 6, 4, 384, 6, 4, 80, "tiny"),
        new(512, 8, 6, 512, 8, 6, 80, "base"),
        new(768, 12, 12, 768, 12, 12, 80, "small"),
        new(1024, 16, 24, 1024, 16, 24, 80, "medium"),
        new(1280, 20, 32, 1280, 20, 32, 80, "large.v2"),
        new(1280, 20, 32, 1280, 20, 32, 128, "large.v3"),
        new(1280, 20, 32, 1280, 20, 4, 128, "large.v3.turbo")
    ];

    /// <summary>The preset name for whisper-cli's -dtw option, or null when the model is not one of the known shapes.</summary>
    internal static string? Read(Stream model, string? fileName)
    {
        long position = model.Position;
        try
        {
            model.Position = 0;
            var header = new byte[48];
            if (model.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length) return null;
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic) return null;
            var values = new int[11];
            for (int index = 0; index < values.Length; index++) values[index] = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4 + index * 4));
            int Value(int index) => values[index];
            int vocabulary = Value(0), audioContext = Value(1), textContext = Value(5);
            if (audioContext != 1500 || textContext != 448) return null;
            var shape = Shapes.FirstOrDefault(item => item.AudioState == Value(2) && item.AudioHead == Value(3) && item.AudioLayer == Value(4) &&
                item.TextState == Value(6) && item.TextHead == Value(7) && item.TextLayer == Value(8) && item.Mels == Value(9));
            if (shape is null) return null;
            if (shape.Mels == 128) return vocabulary == 51866 ? shape.Name : null;
            if (vocabulary == 51864) return shape.Name.StartsWith("large", StringComparison.Ordinal) ? null : shape.Name + ".en";
            if (vocabulary != 51865) return null;
            // large-v1 and large-v2 share one header; only the file name can tell them apart.
            if (shape.Name == "large.v2" && fileName is not null &&
                (fileName.Contains("large-v1", StringComparison.OrdinalIgnoreCase) || fileName.Contains("large.v1", StringComparison.OrdinalIgnoreCase)))
                return "large.v1";
            return shape.Name;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException) { return null; }
        finally { model.Position = position; }
    }
}

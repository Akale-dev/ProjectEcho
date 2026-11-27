using System.Text.Json;
using ProjectEcho.Core;

namespace ProjectEcho.Capture.Windows;

public enum ReservationAction { Wait, Start, Expired, Restarted, Ambiguous, OutputMissing }

public sealed record ReservationDecision(ReservationAction Action, ProcessIdentity? Root = null,
    AudioDevice? Output = null, AudioDevice? Microphone = null);

/// <summary>A single explicit choice of a tree or an output device. Window titles are never stored.</summary>
public sealed record ScheduledRecording(int Version, DateTimeOffset Due, ProcessIdentity? Root, AudioDevice? Output,
    AudioDevice? Microphone, bool MicrophoneEnabled, bool Rematch, bool KeepAwake, RecordingAutoStopOptions AutoStop,
    string Title, string Project)
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    public void Validate()
    {
        if (Version != 1 || Due == default || (Root is null) == (Output is null) ||
            Root is not null && (Root.ProcessId <= 0 || Root.StartTimeUtcTicks <= 0 ||
                !Path.IsPathFullyQualified(Root.ExecutablePath) || SourceDiscovery.IsBroadRoot(Root)) ||
            Output is not null && string.IsNullOrWhiteSpace(Output.Id) ||
            Microphone is not null && string.IsNullOrWhiteSpace(Microphone.Id) || MicrophoneEnabled && Microphone is null ||
            AutoStop is null || string.IsNullOrWhiteSpace(Title) || Project != SessionDefaults.DefaultProject)
            throw new InvalidDataException("Invalid recording reservation.");
        AutoStop.Validate();
    }

    public bool MissedOnRestart(DateTimeOffset now) => Due <= now;

    public ReservationDecision Evaluate(DateTimeOffset now, IReadOnlyList<ProcessIdentity> roots,
        IReadOnlyList<AudioDevice> outputs, IReadOnlyList<AudioDevice> microphones)
    {
        if (now < Due) return new(ReservationAction.Wait);
        if (now - Due >= Grace) return new(ReservationAction.Expired);
        var microphone = MicrophoneEnabled ? microphones.FirstOrDefault(mic => mic.Id == Microphone?.Id) : null;
        if (Root is null)
        {
            var output = outputs.FirstOrDefault(device => device.Id == Output!.Id);
            return output is null ? new(ReservationAction.OutputMissing) : new(ReservationAction.Start, Output: output, Microphone: microphone);
        }
        var matches = roots.Where(root => string.Equals(root.ExecutablePath, Root.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(root => (root.ProcessId, root.StartTimeUtcTicks)).ToArray();
        var original = matches.FirstOrDefault(root => root.ProcessId == Root.ProcessId && root.StartTimeUtcTicks == Root.StartTimeUtcTicks);
        if (original is not null) return new(ReservationAction.Start, original, Microphone: microphone);
        if (matches.Length == 0) return new(ReservationAction.Wait);
        if (!Rematch) return new(ReservationAction.Restarted);
        return matches.Length == 1 ? new(ReservationAction.Start, matches[0], Microphone: microphone) : new(ReservationAction.Ambiguous);
    }

    public static ScheduledRecording? Load(string path)
    {
        M1Paths.NoReparseAncestors(path);
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 65536) throw new InvalidDataException("Invalid recording reservation size.");
            var saved = JsonSerializer.Deserialize<ScheduledRecording>(stream, Json) ?? throw new InvalidDataException();
            saved.Validate();
            return saved;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save(string path)
    {
        Validate();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(this, Json);
        if (bytes.Length > 65536) throw new InvalidDataException("Recording reservation is too large.");
        M1Paths.NoReparseAncestors(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            // The normal app is single-instance. Never overwrite another unconsumed reservation.
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    public static void Clear(string path)
    {
        M1Paths.NoReparseAncestors(path);
        File.Delete(path);
    }
}

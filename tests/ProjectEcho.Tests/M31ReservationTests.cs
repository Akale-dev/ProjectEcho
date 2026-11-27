using ProjectEcho.Capture.Windows;
using ProjectEcho.Core;

internal static class M31ReservationTests
{
    internal static void Register(Action<string, Action> run, string folder)
    {
        var due = new DateTimeOffset(2035, 3, 9, 9, 30, 0, TimeSpan.FromHours(8));
        var root = new ProcessIdentity(984201, 10, @"C:\Synthetic\Meeting.exe", "Meeting");
        var mic = new AudioDevice("reserved-mic", "Reserved");
        var other = new AudioDevice("other-mic", "Other");
        var saved = new ScheduledRecording(1, due, root, null, mic, true, true, true, new(true, 10), "预约", SessionDefaults.DefaultProject);
        var restarted = root with { StartTimeUtcTicks = 49 };
        ReservationDecision Check(ScheduledRecording item, DateTimeOffset time, params ProcessIdentity[] roots)
            => item.Evaluate(time, roots, [], [other]);
        static void Need(bool value) { if (!value) throw new InvalidDataException("Unexpected recording reservation decision."); }
        run("T270 scheduled recording fires at the synthetic deadline only", () =>
        {
            Need(Check(saved, due.AddTicks(-1), root).Action == ReservationAction.Wait);
            Need(Check(saved, due, root, restarted with { ProcessId = 42 }).Root == root);
        });
        run("T270 missing tree waits for ten minutes from the reservation, including skip mode", () =>
        {
            Need(Check(saved with { Rematch = false }, due.AddMinutes(6)).Action == ReservationAction.Wait);
            Need(Check(saved, due.AddMinutes(10).AddTicks(-1), restarted).Root == restarted);
            Need(Check(saved, due.AddMinutes(10), root).Action == ReservationAction.Expired);
        });
        run("T270 PID reuse and ambiguous executable matches cannot widen capture", () =>
        {
            Need(Check(saved, due, restarted with { ExecutablePath = @"C:\Other\Meeting.exe" }).Action == ReservationAction.Wait);
            Need(Check(saved with { Rematch = false }, due, restarted).Action == ReservationAction.Restarted);
            Need(Check(saved, due, restarted, restarted with { ProcessId = 78 }).Action == ReservationAction.Ambiguous);
            Need(Check(saved, due, restarted, restarted).Action == ReservationAction.Start);
        });
        run("T270 device reservations preserve exact output and independent microphone consent", () =>
        {
            Need(Check(saved, due, root) is { Action: ReservationAction.Start, Microphone: null, Output: null });
            var output = new AudioDevice("output", "Output");
            var endpoint = saved with { Root = null, Output = output };
            Need(endpoint.Evaluate(due, [], [other], [mic]).Action == ReservationAction.OutputMissing);
            Need(endpoint.Evaluate(due, [], [output], [mic]).Microphone == mic);
            Need((endpoint with { MicrophoneEnabled = false }).Evaluate(due, [], [output], [mic]).Microphone is null);
        });
        run("T270 atomic save, restart before and after the deadline, consume once", () =>
        {
            string path = Path.Combine(folder, "schedule", "scheduled-recording.json");
            saved.Save(path);
            try { (saved with { Title = "different" }).Save(path); throw new InvalidDataException("Overwrote reservation."); }
            catch (IOException) { }
            var loaded = ScheduledRecording.Load(path)!;
            Need(loaded == saved && !loaded.MissedOnRestart(due.AddTicks(-1)) && loaded.MissedOnRestart(due));
            ScheduledRecording.Clear(path);
            Need(ScheduledRecording.Load(path) is null && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Any());
        });
        run("T270 damaged or incomplete reservations fail before capture", () =>
        {
            string path = Path.Combine(folder, "bad-schedule.json");
            File.WriteAllText(path, "{}");
            try { ScheduledRecording.Load(path); throw new InvalidOperationException("Accepted empty reservation."); }
            catch (System.Text.Json.JsonException) { }
            try { (saved with { Output = other }).Validate(); throw new InvalidOperationException("Accepted ambiguous scope."); }
            catch (InvalidDataException) { }
        });
    }
}

using ProjectEcho.Capture.Windows;

/// <summary>Only synthetic process and window metadata. No process, window or device enumeration.</summary>
internal static class M31ApplicationDiscoveryTests
{
    internal static void Register(Action<string, Action> run)
    {
        run("T01/T05-M3.1 running applications list one row per application tree and name browsers only with a window", Selection);
        run("T01/T05-M3.1 application roots reject reused parents, shell hosts and broad roots", Rejections);
        run("T01-M3.1 a silent application becomes a source rooted at itself that the existing tree checks accept", SilentSource);
    }

    private static ProcessIdentity Id(int pid, long start, string name) => new(pid, start, $"C:\\synthetic\\{name}.exe", name);
    private static void Need(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static void Selection()
    {
        var shell = Id(10, 10, "explorer");
        var chromeMain = Id(100, 100, "chrome"); var chromeHelper = Id(101, 110, "chrome");
        var backgroundEdge = Id(150, 100, "msedge");
        var webex = Id(200, 100, "Webex"); var collab = Id(201, 110, "CiscoCollabHost");
        var zoomInTray = Id(300, 100, "Zoom");
        var editor = Id(400, 100, "Code"); var editorChild = Id(401, 110, "notepad");
        var all = new[] { shell, chromeMain, chromeHelper, backgroundEdge, webex, collab, zoomInTray, editor, editorChild };
        var identities = all.ToDictionary(item => item.ProcessId);
        var parents = new Dictionary<int, int>
        { [100] = 10, [101] = 100, [150] = 10, [200] = 10, [201] = 200, [300] = 10, [400] = 10, [401] = 400 };
        var names = all.ToDictionary(item => item.ProcessId, item => item.Name);
        // The browser window belongs to a helper process; Webex and its host both have windows; Zoom and Edge have none.
        var windows = new Dictionary<int, string> { [10] = "Desktop", [101] = "Weekly sync", [200] = "Webex", [201] = "Meeting", [400] = "editor", [401] = "notes.txt" };
        var found = ApplicationDiscovery.Select(parents, names, windows, pid => identities.GetValueOrDefault(pid), identity => identity.Name == "explorer");
        Need(found.Select(item => item.Root.ProcessId).SequenceEqual([100, 400, 401, 200, 300]),
            "Applications are not one row per tree in name order: " + string.Join(",", found.Select(item => item.Root.ProcessId)));
        Need(found.Single(item => item.Root == chromeMain) is { Known: true, WindowTitle: "Weekly sync" },
            "A browser window owned by a helper was not attributed to the browser's main process.");
        Need(found.All(item => item.Root != backgroundEdge), "A browser without a window was listed as opened.");
        Need(found.Single(item => item.Root == webex).Known && found.All(item => item.Root != collab),
            "A meeting client's helper was listed beside the client instead of under it.");
        Need(found.Single(item => item.Root == zoomInTray) is { Known: true, WindowTitle: "" }, "A meeting client waiting without a window was not listed.");
        Need(found.Single(item => item.Root == editor) is { Known: false } && found.Single(item => item.Root == editorChild) is { Known: false },
            "Ordinary windows are missing, or a different executable was folded into its parent's tree.");
        Need(found.All(item => item.Root != shell), "A broad shell root was offered.");
    }

    private static void Rejections()
    {
        var reusedParent = Id(500, 300, "chrome"); var child = Id(501, 200, "chrome");
        var frameHost = Id(600, 100, "ApplicationFrameHost"); var unreadable = 700;
        var identities = new Dictionary<int, ProcessIdentity> { [500] = reusedParent, [501] = child, [600] = frameHost };
        var parents = new Dictionary<int, int> { [501] = 500, [700] = 501 };
        var names = new Dictionary<int, string> { [500] = "chrome", [501] = "chrome", [600] = "ApplicationFrameHost", [700] = "zoom" };
        var windows = new Dictionary<int, string> { [501] = "Tab", [600] = "Store app", [unreadable] = "hidden" };
        var found = ApplicationDiscovery.Select(parents, names, windows, pid => identities.GetValueOrDefault(pid), _ => false);
        Need(found.Count == 1 && found[0].Root == child, "A parent started after its child, a shell window host or an unreadable process was accepted: " +
            string.Join(",", found.Select(item => item.Root.ProcessId)));
        var cyclic = new Dictionary<int, int> { [500] = 501, [501] = 500 };
        identities[500] = reusedParent with { StartTimeUtcTicks = 200 };
        Need(ApplicationDiscovery.Select(cyclic, names, new Dictionary<int, string> { [501] = "Tab" }, pid => identities.GetValueOrDefault(pid), _ => false).Count == 1,
            "A parent cycle did not end in exactly one application.");
    }

    private static void SilentSource()
    {
        var root = Id(800, 100, "Zoom");
        var source = ApplicationDiscovery.ToSource(new(root, "", true));
        Need(source.Root == root && source.AudioProcess == root && source.EndpointId.Length == 0 && source.EndpointName.Length == 0 &&
            source.SessionState.Length == 0, "A silent application source names an audio process, endpoint or session it does not have.");
        var identities = new Dictionary<int, ProcessIdentity> { [800] = root };
        PreviewProcessTree Tree() => new(new Dictionary<int, int>(), pid => identities.GetValueOrDefault(pid));
        Need(Tree().SelectionMatches(source), "The existing tree check rejects a source rooted at the application itself.");
        identities[800] = root with { StartTimeUtcTicks = 101 };
        Need(!Tree().SelectionMatches(source), "A reused PID passed as the picked application.");
        Need(ApplicationDiscovery.IsKnown("ms-teams") && ApplicationDiscovery.IsKnown("FIREFOX") && !ApplicationDiscovery.IsKnown("notepad"),
            "Known browser and meeting client names are not matched case-insensitively.");
    }
}

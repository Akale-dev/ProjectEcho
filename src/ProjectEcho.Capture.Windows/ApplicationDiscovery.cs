using System.Runtime.InteropServices;
using System.Text;

namespace ProjectEcho.Capture.Windows;

/// <summary>A running application the user may pick as a process-tree source before it has an audio session.</summary>
public sealed record ApplicationCandidate(ProcessIdentity Root, string WindowTitle, bool Known);

/// <summary>
/// Lists running applications by identity and window title only. No audio client, session, hook or
/// capture is opened here; choosing one is still the user's explicit action and is validated again at start.
/// </summary>
public static class ApplicationDiscovery
{
    // Listed as soon as they have a window, without waiting for sound.
    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "chromium", "zen", "librewolf", "waterfox",
        "360se", "360chrome", "qqbrowser", "sogouexplorer"
    };
    // Listed whenever they are running: a meeting client often waits in the tray without a window.
    private static readonly HashSet<string> MeetingApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "zoom", "webex", "ciscocollabhost", "webexmta", "atmgr", "ptoneclk", "ms-teams", "teams", "lync", "skype",
        "wemeetapp", "voovmeetingapp", "dingtalk", "feishu", "lark", "wechat", "weixin", "wxwork", "qq", "tim",
        "slack", "discord", "g2mcomm", "ringcentral", "bluejeans"
    };
    // Shell processes that own windows on behalf of other applications; their own trees are not those applications.
    private static readonly HashSet<string> WindowHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "applicationframehost", "textinputhost", "shellexperiencehost", "startmenuexperiencehost", "searchhost",
        "searchapp", "lockapp", "systemsettings", "widgets", "widgetservice"
    };

    public static bool IsKnown(string processName) => Browsers.Contains(processName) || MeetingApps.Contains(processName);

    public static IReadOnlyList<ApplicationCandidate> Enumerate()
    {
        var processes = SourceDiscovery.ReadProcesses();
        return Select(processes.ToDictionary(pair => pair.Key, pair => pair.Value.Parent),
            processes.ToDictionary(pair => pair.Key, pair => pair.Value.Name), ReadWindowTitles(),
            SourceDiscovery.TryIdentity, SourceDiscovery.IsBroadRoot);
    }

    /// <summary>The source for an application without an audio session: the tree is rooted at the application itself.</summary>
    public static ProcessSource ToSource(ApplicationCandidate candidate) => new(candidate.Root, candidate.Root, "", "", "",
        $"{candidate.Root.Name} · PID {candidate.Root.ProcessId} 进程树 · 尚无音频会话");

    /// <summary>Pure selection over one process snapshot; injectable for tests.</summary>
    internal static IReadOnlyList<ApplicationCandidate> Select(IReadOnlyDictionary<int, int> parents,
        IReadOnlyDictionary<int, string> names, IReadOnlyDictionary<int, string> windowTitles,
        Func<int, ProcessIdentity?> resolve, Func<ProcessIdentity, bool> isBroadRoot)
    {
        var identities = new Dictionary<int, ProcessIdentity?>();
        ProcessIdentity? Identity(int pid)
        {
            if (!identities.TryGetValue(pid, out var identity)) identities[pid] = identity = resolve(pid);
            return identity;
        }
        // A parent newer than its child is a reused PID, not the real parent.
        ProcessIdentity? Parent(ProcessIdentity child) => parents.TryGetValue(child.ProcessId, out int pid) && pid != child.ProcessId &&
            Identity(pid) is { } parent && parent.StartTimeUtcTicks <= child.StartTimeUtcTicks ? parent : null;
        // The application is the highest ancestor running the same executable: a browser's main process, not one of its helpers.
        ProcessIdentity Top(ProcessIdentity process)
        {
            var current = process;
            var seen = new HashSet<int>();
            while (seen.Add(current.ProcessId) && seen.Count <= 32 && Parent(current) is { } parent &&
                   string.Equals(parent.ExecutablePath, current.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                current = parent;
            return current;
        }

        var found = new Dictionary<int, (ProcessIdentity Root, string Title)>();
        void Add(int pid, string title)
        {
            if (Identity(pid) is not { } process) return;
            var root = Top(process);
            if (isBroadRoot(root) || WindowHosts.Contains(root.Name)) return;
            if (!found.TryGetValue(root.ProcessId, out var existing)) found[root.ProcessId] = (root, title);
            else if (existing.Title.Length == 0 && title.Length != 0) found[root.ProcessId] = (existing.Root, title);
        }
        foreach (var window in windowTitles.OrderBy(pair => pair.Key)) Add(window.Key, window.Value);
        foreach (var process in names.Where(pair => MeetingApps.Contains(pair.Value)).OrderBy(pair => pair.Key)) Add(process.Key, "");

        // One row per known application: a known helper that runs under another known application belongs to that one.
        bool UnderKnownApplication(ProcessIdentity root)
        {
            var seen = new HashSet<int> { root.ProcessId };
            var current = root;
            while (seen.Count <= 32 && Parent(current) is { } parent && seen.Add(parent.ProcessId))
            {
                var owner = Top(parent);
                if (found.ContainsKey(owner.ProcessId) && IsKnown(owner.Name)) return true;
                current = parent;
            }
            return false;
        }
        return found.Values.Where(item => !(IsKnown(item.Root.Name) && UnderKnownApplication(item.Root)))
            .Select(item => new ApplicationCandidate(item.Root, item.Title, IsKnown(item.Root.Name)))
            .OrderBy(item => item.Root.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Root.ProcessId).ToArray();
    }

    // Visible, unowned, titled top-level windows that are not tool windows and not cloaked by the shell.
    private static Dictionary<int, string> ReadWindowTitles()
    {
        var titles = new Dictionary<int, string>();
        var buffer = new StringBuilder(512);
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || GetWindow(window, 4) != IntPtr.Zero) return true;
            if ((GetWindowLongPtr(window, -20).ToInt64() & 0x80) != 0) return true;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            buffer.Clear();
            if (GetWindowText(window, buffer, buffer.Capacity) <= 0) return true;
            GetWindowThreadProcessId(window, out uint pid);
            if (pid != 0 && pid <= int.MaxValue) titles.TryAdd((int)pid, buffer.ToString());
            return true;
        }, IntPtr.Zero);
        return titles;
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}

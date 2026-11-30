using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ProjectEcho.Core.Transcription;

// M3.2: subtitle names, saving into a subtitle, saving as a named copy and deleting subtitles. Synthetic files only.
internal static class M32SubtitleTests
{
    internal static void Register(Action<string, Action> run, string output)
    {
        string root = Path.Combine(output, "m32-subtitles"); Directory.CreateDirectory(root);
        run("T344-SYNTH M3.2 imports take numbered names kept beside an unchanged revision schema", () => Names(root));
        run("T345-SYNTH M3.2 the numbering rule for taken names", NumberingRule);
        run("T346-SYNTH M3.2 save writes only text and times into the same revision and refuses a stale base", () => Overwrite(root));
        run("T347-SYNTH M3.2 save as needs a free exact name and may copy without edits", () => SaveAs(root));
        run("T348-SYNTH M3.2 deleting an import keeps the subtitles saved from it readable, then clears its source", () => Delete(root));
        run("T349-SYNTH M3.2 unsaved edits move onto a subtitle saved in place; damaged names never block reading or importing", () => Robustness(root));
        run("T353-SYNTH M3.2 two processes take turns on one meeting: a save as waits for a deletion; a held meeting is reported, then written", () => TwoProcesses(root));
        run("T354-SYNTH M3.2 refreshed drafts merge text, start and end separately and never revert a change saved elsewhere", () => FieldMerge(root));
        run("T355-SYNTH M3.2 deleting a subtitle drops the search index, and searches wait for a writer", () => SearchIndex(root));
        run("T358-SYNTH M3.2 cancel stops a save, import or deletion whose rename is held up; once renamed it stands", () => CancelBeforeRename(root));
        run("T359-SYNTH M3.2 waiting for a meeting held inside the same process can be cancelled and has the same time limit", () => WaitInProcess(root));
        run("T360-SYNTH M3.2 deleting a subtitle also removes search indexes set aside by a rebuild, and reports one it cannot", () => SetAsideIndexes(root));
        run("T361-SYNTH M3.2 bytes that are not UTF-8 or UTF-16 text are reported as unreadable data", () => Undecodable(root));
        run("T363-SYNTH M3.2 deleting a subtitle removes only indexes named as a rebuild sets them aside; other files beside them stay", () => SetAsideNamesOnly(root));
    }

    // Codex 108 #2. A rename held up by another program is retried; until it succeeds nothing has changed, so cancel stops
    // it at once (not when the program lets go). A rename that has happened stands.
    private static void CancelBeforeRename(string root)
    {
        // Saving into a subtitle: its revision file is held open (readers may still read it), so replacing it waits.
        var (meeting, before) = Fixture(root, "cancel-rename");
        string folder = Folder(meeting, before), revisionFile = Path.Combine(folder, "revision.json");
        var draft = new TranscriptRevisionDraft(before);
        draft.Set(before.Segments[0], "取消的修改", "00:00:01.123", "00:00:02.456");
        string saved = CancelWhileHeld(token => TranscriptService.OverwriteRevision(meeting, before, draft.BuildSegments(), token),
            () => new FileStream(revisionFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        M3TranscriptTests.Need(saved == "cancelled" && TranscriptService.Load(meeting, before.RevisionId).Segments[0].Text == "第一句" &&
            Directory.GetFiles(folder, "*.tmp").Length == 0, "取消后，被占用而在重试的保存仍写入了字幕，或留下了临时文件：" + saved);
        // Not cancelled: the same save goes through once the file is let go.
        using (var cancel = new CancellationTokenSource())
        {
            var holder = new FileStream(revisionFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var save = Task.Run(() => TranscriptService.OverwriteRevision(meeting, before, draft.BuildSegments(), cancel.Token));
            Thread.Sleep(150); holder.Dispose();
            M3TranscriptTests.Need(save.Wait(TimeSpan.FromSeconds(10)) && save.Result.Segments[0].Text == "取消的修改", "解除占用后保存没有完成。");
            cancel.Cancel();
            M3TranscriptTests.Need(TranscriptService.Load(meeting, before.RevisionId).Segments[0].Text == "取消的修改", "已完成的保存在之后取消时被撤回。");
        }

        // Importing: a file in the new subtitle's staging folder is held, so publishing the folder waits. The folder is made
        // by the import, so the hook takes the handle just before the rename.
        int listed = TranscriptService.ListRevisions(meeting).Count;
        string? staging = null; FileStream? stagingHandle = null;
        TranscriptService.BeforePublishRenameForTest = pending =>
        {
            stagingHandle = new FileStream(Path.Combine(pending, "revision.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            staging = pending;
        };
        string imported;
        try
        {
            imported = CancelWhileHeld(token => TranscriptService.Import(new(meeting, "cancel-rename", 10000, Path.Combine(meeting, "input.srt"),
                IsSynthetic: true, SubtitleName: "取消的导入"), token), () => WaitFor(() => stagingHandle), holdAfterStart: true);
        }
        finally { TranscriptService.BeforePublishRenameForTest = null; stagingHandle?.Dispose(); }
        M3TranscriptTests.Need(imported == "cancelled" && TranscriptService.ListRevisions(meeting).Count == listed &&
            !TranscriptService.ListNames(meeting).Contains("取消的导入") && Directory.Exists(staging),
            "取消后，被占用而在重试的导入仍然发布了字幕：" + imported);

        // Deleting: a file of the subtitle is held open, so moving its folder out of the listing waits.
        var copy = TranscriptService.CreateEditedRevision(meeting, before.RevisionId, TranscriptService.Load(meeting, before.RevisionId).Segments, name: "待删副本");
        string copyFile = Path.Combine(Folder(meeting, copy), "revision.json");
        string deleted = CancelWhileHeld(token => TranscriptService.DeleteRevision(meeting, copy.RevisionId, token),
            () => new FileStream(copyFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        M3TranscriptTests.Need(deleted == "cancelled" && TranscriptService.Load(meeting, copy.RevisionId).Name == "待删副本",
            "取消后，被占用而在重试的删除仍然删掉了字幕：" + deleted);
        M3TranscriptTests.Need(TranscriptService.DeleteRevision(meeting, copy.RevisionId).FilesRemoved &&
            TranscriptService.ListRevisions(meeting).All(revision => revision.RevisionId != copy.RevisionId), "解除占用后删除没有完成。");
    }

    // Takes the handle that holds up the write's rename (before the write starts, or, for a file the write makes, from the
    // hook once it has started), cancels while the rename is being retried, then lets go. "cancelled" means cancel was
    // noticed while the handle was still held.
    private static string CancelWhileHeld(Func<CancellationToken, object> write, Func<FileStream> hold, bool holdAfterStart = false)
    {
        using var cancel = new CancellationTokenSource();
        FileStream? held = holdAfterStart ? null : hold();
        Task<string>? task = null;
        try
        {
            task = Task.Run(() =>
            {
                try { write(cancel.Token); return "done"; }
                catch (OperationCanceledException) { return "cancelled"; }
                catch (Exception ex) { return "failed: " + ex.Message; }
            });
            if (holdAfterStart) held = hold();
            Thread.Sleep(300); // at least one rename attempt has failed and the next is waiting
            if (task.IsCompleted) return "finished while held: " + task.Result;
            cancel.Cancel();
            if (!task.Wait(TimeSpan.FromMilliseconds(600))) return "still waiting after cancel";
            return task.Result;
        }
        finally { held?.Dispose(); task?.Wait(TimeSpan.FromSeconds(10)); }
    }

    private static T WaitFor<T>(Func<T?> value) where T : class
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (value() is { } found) return found;
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new InvalidDataException("等待的文件没有出现。");
            Thread.Sleep(1);
        }
    }

    // Codex 108 #7. Another task of this process holding the meeting (a search, a recognition result being saved) is waited
    // for as another process is: cancel is noticed at once, and the wait ends with a reason at the same time limit.
    private static void WaitInProcess(string root)
    {
        var (meeting, import) = Fixture(root, "in-process-wait");
        string full = TranscriptFiles.Meeting(meeting);
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var holder = Task.Run(() => MeetingWriteLock.Run(full, CancellationToken.None, () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(30)); }));
        long cancelledAfter, timedOutAfter; string timedOut;
        try
        {
            M3TranscriptTests.Need(entered.Wait(TimeSpan.FromSeconds(10)), "持有会议的任务没有开始。");
            using var cancel = new CancellationTokenSource();
            var save = Task.Run(() =>
            {
                try { TranscriptService.CreateEditedRevision(meeting, import.RevisionId, import.Segments, cancellationToken: cancel.Token, name: "等待中取消"); return "saved"; }
                catch (OperationCanceledException) { return "cancelled"; }
            });
            M3TranscriptTests.Need(!save.Wait(300), "保存没有等待同一进程里持有会议的任务。");
            var clock = Stopwatch.StartNew(); cancel.Cancel();
            M3TranscriptTests.Need(save.Wait(TimeSpan.FromSeconds(5)) && save.Result == "cancelled", "等待会议时取消没有生效：" + save.Result);
            cancelledAfter = clock.ElapsedMilliseconds;
            M3TranscriptTests.Need(cancelledAfter < 500, $"等待会议时取消用了 {cancelledAfter} ms 才生效。");
            var limit = MeetingWriteLock.Timeout;
            MeetingWriteLock.Timeout = TimeSpan.FromMilliseconds(600);
            try
            {
                clock.Restart();
                timedOut = Task.Run(() =>
                {
                    try { TranscriptService.CreateEditedRevision(meeting, import.RevisionId, import.Segments, name: "等待超时"); return "saved"; }
                    catch (InvalidDataException ex) { return ex.Message; }
                }).Result;
                timedOutAfter = clock.ElapsedMilliseconds;
            }
            finally { MeetingWriteLock.Timeout = limit; }
        }
        finally { release.Set(); holder.Wait(TimeSpan.FromSeconds(30)); }
        M3TranscriptTests.Need(timedOut == "这场会议的字幕还有一项操作在进行，请稍后再试。" && timedOutAfter is >= 550 and < 5000,
            $"同一进程里等待会议没有按时限说明原因：{timedOut}（{timedOutAfter} ms）");
        M3TranscriptTests.Need(TranscriptService.ListNames(meeting).SequenceEqual(["手动导入"]) &&
            TranscriptService.CreateEditedRevision(meeting, import.RevisionId, import.Segments, name: "之后保存").Name == "之后保存",
            "取消或超时的保存留下了字幕，或会议放开后无法保存。");
    }

    // Codex 108 #1. A search index of an older format is set aside (search.sqlite3.rebuild-*) and rebuilt; that copy holds
    // the same text, so deleting a subtitle removes it too, and a copy it cannot remove makes the deletion say so.
    private static void SetAsideIndexes(string root)
    {
        var (meeting, import) = Fixture(root, "set-aside-index");
        string transcripts = Path.Combine(meeting, "transcripts"), database = Path.Combine(transcripts, "search.sqlite3");
        TranscriptRevision SecretCopy(string name) => TranscriptService.CreateEditedRevision(meeting, import.RevisionId,
            import.Segments.Select((s, i) => i == 0 ? s with { Text = "只在副本里的机密句" + name } : s).ToArray(), name: name);
        void SetAside()
        {
            M3TranscriptTests.Need(TranscriptService.Search(meeting, "机密句").Count >= 1, "搜索没有建立索引。");
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand(); command.CommandText = "PRAGMA user_version=0"; command.ExecuteNonQuery();
            }
            M3TranscriptTests.Need(TranscriptService.Search(meeting, "机密句").Count >= 1 && SetAsideFiles().Length >= 1, "旧格式索引没有被另存并重建。");
        }
        string[] SetAsideFiles() => Directory.GetFiles(transcripts, "search.sqlite3.rebuild-*");
        var first = SecretCopy("甲");
        SetAside();
        var deleted = TranscriptService.DeleteRevision(meeting, first.RevisionId);
        M3TranscriptTests.Need(deleted.FilesRemoved && Directory.GetFiles(transcripts, "search.sqlite3*").Length == 0,
            "删除字幕后，重建时另存的索引仍留在磁盘上：" + string.Join(", ", Directory.GetFiles(transcripts, "search.sqlite3*").Select(Path.GetFileName)));
        // A set-aside copy held open by another program cannot go now: the deletion says so, and the next one removes it.
        var second = SecretCopy("乙"); var third = SecretCopy("丙");
        SetAside();
        string heldCopy = SetAsideFiles()[0];
        TranscriptDeletion blocked;
        using (new FileStream(heldCopy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            blocked = TranscriptService.DeleteRevision(meeting, second.RevisionId);
        M3TranscriptTests.Need(!blocked.FilesRemoved && File.Exists(heldCopy) && !File.Exists(database),
            "无法删除的索引副本没有反映在删除结果里，或活动索引没有删除。");
        M3TranscriptTests.Need(TranscriptService.DeleteRevision(meeting, third.RevisionId).FilesRemoved &&
            Directory.GetFiles(transcripts, "search.sqlite3*").Length == 0, "下一次删除没有清理之前留下的索引副本。");
    }

    // Codex 108 #3. Text that is neither UTF-8 nor BOM-marked UTF-16 makes a file unreadable data (InvalidDataException),
    // whether it is a stored revision or a file being imported; the subtitles that can be read stay usable.
    private static void Undecodable(string root)
    {
        var (meeting, _) = Fixture(root, "undecodable");
        string broken = Path.Combine(meeting, "transcripts", "reviewed", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(broken);
        File.WriteAllBytes(Path.Combine(broken, "revision.json"), [0x7b, 0xff]);
        Exception? listing = null;
        try { TranscriptService.ListRevisions(meeting); } catch (Exception ex) { listing = ex; }
        string legacy = Path.Combine(meeting, "legacy-encoding.srt");
        // "第一句" in GBK, as an older Chinese editor might save it.
        File.WriteAllBytes(legacy, System.Text.Encoding.ASCII.GetBytes("1\n00:00:01,000 --> 00:00:02,000\n")
            .Concat(new byte[] { 0xB5, 0xDA, 0xD2, 0xBB, 0xBE, 0xE4, (byte)'\n' }).ToArray());
        Exception? importing = null;
        try { TranscriptService.Import(new(meeting, "undecodable", 10000, legacy, IsSynthetic: true)); } catch (Exception ex) { importing = ex; }
        M3TranscriptTests.Need(listing is InvalidDataException && listing.Message.Contains("UTF-8", StringComparison.Ordinal) &&
            importing is InvalidDataException && importing.Message.Contains("UTF-8", StringComparison.Ordinal),
            $"无法解码的文字没有作为数据读取失败报告：{listing?.GetType().Name} {listing?.Message} / {importing?.GetType().Name} {importing?.Message}");
        Directory.Delete(broken, recursive: true);
        M3TranscriptTests.Need(TranscriptService.ListRevisions(meeting).Count == 1 && TranscriptService.ListNames(meeting).SequenceEqual(["手动导入"]),
            "无法解码的文件影响了其他字幕。");
    }

    // Codex 109 #1. An earlier index is a file named exactly as a rebuild names it: search.sqlite3.rebuild-, 32 hexadecimal
    // digits and a SQLite suffix. A note or any other file whose name only starts the same way stays where it is.
    private static void SetAsideNamesOnly(string root)
    {
        var (meeting, import) = Fixture(root, "set-aside-names");
        string transcripts = Path.Combine(meeting, "transcripts"), database = Path.Combine(transcripts, "search.sqlite3");
        var copy = TranscriptService.CreateEditedRevision(meeting, import.RevisionId, import.Segments, name: "待删副本");
        TranscriptService.Search(meeting, "第一句");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand(); command.CommandText = "PRAGMA user_version=0"; command.ExecuteNonQuery();
        }
        TranscriptService.Search(meeting, "第一句");
        string id = Guid.NewGuid().ToString("N");
        // The copy this rebuild set aside, and one with every SQLite suffix as an earlier rebuild could have left.
        string[] earlier = [.. Directory.GetFiles(transcripts, "search.sqlite3.rebuild-*"),
            .. new[] { "", "-journal", "-wal", "-shm" }.Select(suffix => Path.Combine(transcripts, "search.sqlite3.rebuild-" + id + suffix))];
        string[] kept = ["search.sqlite3.rebuild-notes.txt", "operator-notes.txt", "search.sqlite3.rebuild-" + id + ".txt",
            "search.sqlite3.rebuild-" + id[..31], "search.sqlite3.rebuild-" + id + "-wal.bak", "search.sqlite3.rebuild-" + Guid.NewGuid().ToString("D"),
            "search.sqlite3.backup"];
        foreach (string file in earlier.Where(file => !File.Exists(file))) File.WriteAllText(file, "earlier index");
        foreach (string name in kept) File.WriteAllText(Path.Combine(transcripts, name), "user file " + name);
        M3TranscriptTests.Need(earlier.Length == 5 && File.Exists(database), "重建没有另存旧索引，或没有建立新索引。");
        var deleted = TranscriptService.DeleteRevision(meeting, copy.RevisionId);
        M3TranscriptTests.Need(deleted.FilesRemoved && !File.Exists(database) && earlier.All(file => !File.Exists(file)) &&
            kept.All(name => File.ReadAllText(Path.Combine(transcripts, name)) == "user file " + name),
            "删除字幕时删了名称相近的其他文件，或漏删了重建时另存的索引：" +
            string.Join(", ", Directory.GetFiles(transcripts).Select(Path.GetFileName)));
    }

    // Codex 107 #1. Two Windows sessions can open one data folder; the meeting write lock is a file, so it holds across processes.
    private static void TwoProcesses(string root)
    {
        var (meeting, import) = Fixture(root, "two-processes");
        string full = TranscriptFiles.Meeting(meeting), ready = Path.Combine(root, "two-processes.ready");
        Process? child = null; bool waited = false;
        // Right after the deletion has listed what depends on the import, another process reads it and saves a copy of it.
        TranscriptService.DeleteListedForTest = listed =>
        {
            if (!string.Equals(listed, full, StringComparison.OrdinalIgnoreCase) || child is not null) return;
            child = Child("--m32-save-as-child", full, import.RevisionId, ready);
            var clock = Stopwatch.StartNew();
            while (!File.Exists(ready) && !child.HasExited && clock.Elapsed < TimeSpan.FromSeconds(60)) Thread.Sleep(20);
            // The copy was read and its save started: it must wait for this deletion.
            waited = File.Exists(ready) && !child.WaitForExit(1500);
        };
        TranscriptDeletion deleted;
        try { deleted = TranscriptService.DeleteRevision(meeting, import.RevisionId); }
        finally { TranscriptService.DeleteListedForTest = null; }
        M3TranscriptTests.Need(child is not null && child.WaitForExit(60000), "另一进程的另存没有结束。");
        using (child)
        {
            string said = child!.StandardOutput.ReadToEnd().Trim();
            M3TranscriptTests.Need(waited && child.ExitCode == 3, $"另一进程的另存没有等删除完成（退出码 {child.ExitCode}：{said}）。");
        }
        M3TranscriptTests.Need(deleted.FilesRemoved && TranscriptService.ListRevisions(meeting).Count == 0 && TranscriptService.ListNames(meeting).Count == 0 &&
            !Directory.Exists(Folder(meeting, import)), "删除后留下了另一进程另存的字幕，或整场字幕无法读取。");

        // A meeting another process keeps is waited for, then reported; nothing is written, and the next try succeeds.
        var (held, revision) = Fixture(root, "lock-held");
        string heldReady = Path.Combine(root, "lock-held.ready");
        using var holder = Child("--m32-hold-lock-child", TranscriptFiles.Meeting(held), heldReady);
        var start = Stopwatch.StartNew();
        while (!File.Exists(heldReady) && !holder.HasExited && start.Elapsed < TimeSpan.FromSeconds(60)) Thread.Sleep(20);
        M3TranscriptTests.Need(File.Exists(heldReady), "占用会议的子进程没有启动。");
        var draft = new TranscriptRevisionDraft(revision);
        var input = draft.InputFor(revision.Segments[0]);
        draft.Set(revision.Segments[0], "等另一进程", input.Start, input.End);
        var limit = MeetingWriteLock.Timeout;
        MeetingWriteLock.Timeout = TimeSpan.FromMilliseconds(600);
        try
        {
            var clock = Stopwatch.StartNew();
            string? refused = null;
            try { TranscriptService.OverwriteRevision(held, revision, draft.BuildSegments()); }
            catch (InvalidDataException ex) { refused = ex.Message; }
            M3TranscriptTests.Need(refused is not null && refused.Contains("另一个窗口", StringComparison.Ordinal) && clock.ElapsedMilliseconds >= 500,
                "另一进程占用会议时，保存没有等待并说明原因：" + refused);
            M3TranscriptTests.Need(TranscriptService.Load(held, revision.RevisionId).Segments[0].Text == "第一句", "被拒绝的保存改了字幕。");
            holder.StandardInput.WriteLine(); holder.StandardInput.Close();
            M3TranscriptTests.Need(holder.WaitForExit(60000) && holder.ExitCode == 0, "占用会议的子进程没有结束。");
            TranscriptService.OverwriteRevision(held, revision, draft.BuildSegments());
            M3TranscriptTests.Need(TranscriptService.Load(held, revision.RevisionId).Segments[0].Text == "等另一进程", "另一进程放开后仍无法保存。");
        }
        finally
        {
            MeetingWriteLock.Timeout = limit;
            if (!holder.HasExited) holder.Kill();
        }

        // A lock file that cannot be opened for any other reason (here a folder in its place) is reported at once with
        // that reason; only a file another process holds is waited for.
        var (unusable, kept) = Fixture(root, "lock-unusable");
        string lockPath = Path.Combine(unusable, "transcripts", ".write-lock");
        File.Delete(lockPath); Directory.CreateDirectory(lockPath);
        var edit = new TranscriptRevisionDraft(kept);
        var keptInput = edit.InputFor(kept.Segments[0]);
        edit.Set(kept.Segments[0], "锁文件不可用", keptInput.Start, keptInput.End);
        var watch = Stopwatch.StartNew();
        string? reason = null;
        try { TranscriptService.OverwriteRevision(unusable, kept, edit.BuildSegments()); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidDataException) { reason = ex.Message; }
        M3TranscriptTests.Need(reason is not null && !reason.Contains("另一个窗口", StringComparison.Ordinal) && watch.ElapsedMilliseconds < 3000,
            $"无法使用的锁文件被当作另一个窗口占用（{watch.ElapsedMilliseconds} ms）：{reason}");
        Directory.Delete(lockPath);
        TranscriptService.OverwriteRevision(unusable, kept, edit.BuildSegments());
        M3TranscriptTests.Need(TranscriptService.Load(unusable, kept.RevisionId).Segments[0].Text == "锁文件不可用", "锁文件恢复后仍无法保存。");
    }

    private static Process Child(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(M32SubtitleTests).Assembly.Location);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    /// <summary>Child of T353: reads the subtitle, says so, then saves a copy of it. 0 saved, 3 refused, 4 timed out waiting.</summary>
    internal static int SaveAsChild(string meeting, string parentId, string ready)
    {
        try
        {
            var parent = TranscriptService.Load(meeting, parentId);
            var edited = parent.Segments.Select((segment, index) => index == 0 ? segment with { Text = "另一进程的另存" } : segment).ToArray();
            File.WriteAllText(ready, "loaded");
            TranscriptService.CreateEditedRevision(meeting, parentId, edited, name: "另一进程的另存", expectedParent: parent);
            Console.WriteLine("saved");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.GetType().Name + ": " + ex.Message);
            return ex.Message.Contains("另一个窗口", StringComparison.Ordinal) ? 4 : 3;
        }
    }

    /// <summary>Child of T353: keeps the meeting's write lock until its input ends.</summary>
    internal static int HoldLockChild(string meeting, string ready)
    {
        MeetingWriteLock.Run(meeting, CancellationToken.None, () => { File.WriteAllText(ready, "held"); _ = Console.ReadLine(); });
        return 0;
    }

    // Codex 107 #2: only the text was edited here while another writer moved the start; refreshing must not move it back.
    private static void FieldMerge(string root)
    {
        var (meeting, before) = Fixture(root, "field-merge");
        TranscriptSegment first = before.Segments[0];
        var mine = new TranscriptRevisionDraft(before);
        var untouched = mine.InputFor(first);
        mine.Set(first, "第一句（只改文字）", untouched.Start, untouched.End);
        var elsewhere = new TranscriptRevisionDraft(before);
        elsewhere.Set(first, first.Text, "00:00:02.000", untouched.End);
        var saved = TranscriptService.OverwriteRevision(meeting, before, elsewhere.BuildSegments());
        M3TranscriptTests.Reject(() => TranscriptService.OverwriteRevision(meeting, before, mine.BuildSegments()));
        var moved = mine.RebaseOnto(saved);
        var written = TranscriptService.OverwriteRevision(meeting, saved, moved.BuildSegments());
        M3TranscriptTests.Need(moved.ConflictedSegmentCount == 0 && written.Segments[0] is { Text: "第一句（只改文字）", StartMs: 2000, EndMs: 2456 } &&
            TranscriptService.Load(meeting, before.RevisionId).Segments[0].StartMs == 2000, "刷新后的草稿把别处保存的开始时间改回去了。");

        // Different fields of one subtitle merge; one field changed on both sides keeps this side's value and is a conflict.
        string Time(long? ms) => TranscriptRevisionDraft.FormatTimestamp(ms);
        var a = written.Segments[0]; var b = written.Segments[1];
        var mine2 = new TranscriptRevisionDraft(written);
        mine2.Set(a, a.Text, "00:00:02.100", Time(a.EndMs));
        mine2.Set(b, "第二句（这边）", Time(b.StartMs), Time(b.EndMs));
        var elsewhere2 = new TranscriptRevisionDraft(written);
        elsewhere2.Set(a, a.Text, Time(a.StartMs), "00:00:02.900");
        elsewhere2.Set(b, "第二句（那边）", Time(b.StartMs), Time(b.EndMs));
        var saved2 = TranscriptService.OverwriteRevision(meeting, written, elsewhere2.BuildSegments());
        var moved2 = mine2.RebaseOnto(saved2);
        var merged = moved2.BuildSegments();
        M3TranscriptTests.Need(moved2.ConflictedSegmentCount == 1 && merged[0] is { StartMs: 2100, EndMs: 2900 } && merged[1].Text == "第二句（这边）",
            "按字段合并的结果不对：" + string.Join(" | ", merged.Select(s => $"{s.Text} {s.StartMs}-{s.EndMs}")));
        // Undoing the conflicting subtitle returns to the saved text.
        moved2.Revert(saved2.Segments[1]);
        M3TranscriptTests.Need(moved2.BuildSegments()[1].Text == "第二句（那边）", "撤销修改没有回到已保存的内容。");

        // The same change made on both sides is no edit any more; untouched times never count as changes.
        var mine3 = new TranscriptRevisionDraft(saved2);
        var c = saved2.Segments[1];
        mine3.Set(c, "第二句（一致）", Time(c.StartMs), Time(c.EndMs));
        var elsewhere3 = new TranscriptRevisionDraft(saved2);
        elsewhere3.Set(c, "第二句（一致）", Time(c.StartMs), Time(c.EndMs));
        var saved3 = TranscriptService.OverwriteRevision(meeting, saved2, elsewhere3.BuildSegments());
        var moved3 = mine3.RebaseOnto(saved3);
        M3TranscriptTests.Need(!moved3.HasChanges && moved3.ConflictedSegmentCount == 0, "两边相同的修改仍被当成未保存的修改或冲突。");
        // Unfinished time input stays the user's own; with that time changed elsewhere it counts as a conflict.
        var mine4 = new TranscriptRevisionDraft(saved3);
        var d = saved3.Segments[0];
        mine4.Set(d, d.Text, "00:00:0", Time(d.EndMs));
        var elsewhere4 = new TranscriptRevisionDraft(saved3);
        elsewhere4.Set(d, d.Text, "00:00:02.200", Time(d.EndMs));
        var moved4 = mine4.RebaseOnto(TranscriptService.OverwriteRevision(meeting, saved3, elsewhere4.BuildSegments()));
        M3TranscriptTests.Need(moved4.ConflictedSegmentCount == 1 && moved4.InputFor(moved4.Parent.Segments[0]).Start == "00:00:0",
            "未写完的时间输入在刷新后丢失。");
    }

    // Codex 107 #4: the index is a copy of every subtitle's text; a deletion drops it, and searches update it under the
    // same meeting lock, so none can write deleted text back.
    private static void SearchIndex(string root)
    {
        var (meeting, import) = Fixture(root, "search-index");
        var copy = TranscriptService.CreateEditedRevision(meeting, import.RevisionId,
            import.Segments.Select((s, i) => i == 0 ? s with { Text = "只在副本里的机密句" } : s).ToArray(), name: "副本");
        string database = Path.Combine(meeting, "transcripts", "search.sqlite3");
        M3TranscriptTests.Need(TranscriptService.Search(meeting, "机密句").Count == 1 && File.Exists(database), "搜索没有建立索引。");
        var deleted = TranscriptService.DeleteRevision(meeting, copy.RevisionId);
        M3TranscriptTests.Need(deleted.FilesRemoved && !File.Exists(database) &&
            !new[] { "-journal", "-wal", "-shm" }.Any(suffix => File.Exists(database + suffix)), "删除字幕后，索引仍留在磁盘上。");
        M3TranscriptTests.Need(TranscriptService.Search(meeting, "机密句").Count == 0 && TranscriptService.Search(meeting, "第一句").Count == 1,
            "删除后搜索结果不对。");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT count(*) FROM segments WHERE revision_id=$id OR instr(folded,$text)>0) + (SELECT count(*) FROM segments_fts WHERE segments_fts MATCH $match)";
            command.Parameters.AddWithValue("$id", copy.RevisionId); command.Parameters.AddWithValue("$text", "机密句");
            command.Parameters.AddWithValue("$match", "\"机密句\"");
            M3TranscriptTests.Need(Convert.ToInt64(command.ExecuteScalar()) == 0, "重建的索引里仍有已删字幕的正文。");
        }

        // A search waits for a writer that holds the meeting.
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        string full = TranscriptFiles.Meeting(meeting);
        var writer = Task.Run(() => MeetingWriteLock.Run(full, CancellationToken.None, () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(30)); }));
        M3TranscriptTests.Need(entered.Wait(TimeSpan.FromSeconds(10)), "写入方没有拿到会议。");
        var search = Task.Run(() => TranscriptService.Search(meeting, "第二句"));
        bool finishedEarly = search.Wait(400);
        release.Set(); writer.Wait(TimeSpan.FromSeconds(30));
        M3TranscriptTests.Need(!finishedEarly && search.Wait(TimeSpan.FromSeconds(30)) && search.Result.Count == 1, "搜索没有等待正在修改字幕的写入方。");
    }

    private static void Robustness(string root)
    {
        var (meeting, before) = Fixture(root, "robustness");
        // Edits begun on the text before a save in place carry over to the saved text, matched by segment.
        var stale = new TranscriptRevisionDraft(before);
        stale.Set(before.Segments[0], "第一句（先保存）", "00:00:01.123", "00:00:02.456");
        stale.Set(before.Segments[1], "第二句（未保存）", "00:00:03.789", "00:00:04.987");
        var saver = new TranscriptRevisionDraft(before);
        saver.Set(before.Segments[0], "第一句（先保存）", "00:00:01.123", "00:00:02.456");
        var after = TranscriptService.OverwriteRevision(meeting, before, saver.BuildSegments());
        M3TranscriptTests.Reject(() => stale.Set(after.Segments[0], "x", "00:00:01.000", "00:00:02.000"));
        var moved = stale.RebaseOnto(after);
        M3TranscriptTests.Need(moved.ChangedSegmentCount == 1 && !moved.IsEdited(after.Segments[0]) && moved.IsEdited(after.Segments[1]) &&
            moved.BuildSegments().Select(s => s.Text).SequenceEqual(["第一句（先保存）", "第二句（未保存）"]),
            "保存后的草稿没有按段迁移，或保留了已保存的修改。");
        moved.Set(after.Segments[0], "第一句（再改）", "00:00:01.123", "00:00:02.456");
        var again = TranscriptService.OverwriteRevision(meeting, after, moved.BuildSegments());
        M3TranscriptTests.Need(again.Segments.Select(s => s.Text).SequenceEqual(["第一句（再改）", "第二句（未保存）"]), "迁移后的草稿无法再次保存。");

        // A name file that is not UTF-8 costs only the name.
        File.WriteAllBytes(Path.Combine(Folder(meeting, before), "name.json"), [0x7b, 0xff, 0xfe, 0x7d]);
        M3TranscriptTests.Need(TranscriptService.Load(meeting, before.RevisionId).Name is null && TranscriptService.ListRevisions(meeting).Count == 1 &&
            TranscriptService.ListNames(meeting).Single() == "手动导入", "非 UTF-8 的名称文件让字幕无法读取。");
        // An undecodable older revision cannot be listed, but it does not stop the next import from being named and saved.
        var broken = TranscriptService.Import(new(meeting, "robustness", 10000, Path.Combine(meeting, "input.srt"), IsSynthetic: true));
        File.Delete(Path.Combine(Folder(meeting, broken), "name.json"));
        File.WriteAllBytes(Path.Combine(Folder(meeting, broken), "revision.json"), [0x7b, 0xc3, 0x28, 0x7d]);
        var next = TranscriptService.Import(new(meeting, "robustness", 10000, Path.Combine(meeting, "input.srt"), IsSynthetic: true));
        M3TranscriptTests.Need(next.Name == "手动导入02" && TranscriptService.Load(meeting, next.RevisionId).Name == "手动导入02",
            "一份无法解码的旧字幕阻止了新的导入。");
    }

    private static (string Directory, TranscriptRevision Revision) Fixture(string root, string name, string? subtitleName = null)
    {
        string meeting = M3TranscriptTests.Meeting(root, name);
        var revision = TranscriptService.Import(new(meeting, name, 10000, M3TranscriptTests.Input(meeting, "input.srt",
            "1\n00:00:01,123 --> 00:00:02,456\n第一句\n\n2\n00:00:03,789 --> 00:00:04,987\n第二句\n"), IsSynthetic: true, SubtitleName: subtitleName));
        return (meeting, revision);
    }

    private static string Folder(string meeting, TranscriptRevision revision) =>
        Path.Combine(meeting, "transcripts", revision.ParentRevisionId is null ? "original" : "reviewed", revision.RevisionId);

    private static void Names(string root)
    {
        var (meeting, first) = Fixture(root, "names");
        string input = Path.Combine(meeting, "input.srt");
        var second = TranscriptService.Import(new(meeting, "names", 10000, input, IsSynthetic: true));
        var third = TranscriptService.Import(new(meeting, "names", 10000, input, "手动导入", IsSynthetic: true));
        var model = TranscriptService.Import(new(meeting, "names", 10000, input, "whisper.cpp", "ggml-base", IsSynthetic: true));
        var modelAgain = TranscriptService.Import(new(meeting, "names", 10000, input, "whisper.cpp", "ggml-base", IsSynthetic: true));
        M3TranscriptTests.Need(first.Name == "手动导入" && second.Name == "手动导入02" && third.Name == "手动导入03" &&
            model.Name == "ggml-base" && modelAgain.Name == "ggml-base 02", "导入名称没有按“手动导入02”规则编号。");
        foreach (var revision in new[] { first, second, third, model, modelAgain })
        {
            string folder = Folder(meeting, revision);
            using var name = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "name.json")));
            M3TranscriptTests.Need(name.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
                name.RootElement.GetProperty("name").GetString() == revision.Name, "名称文件内容不对。");
            // Older readers deserialize revision.json with the same strict options: no unknown member may appear.
            string json = File.ReadAllText(Path.Combine(folder, "revision.json"));
            M3TranscriptTests.Need(!JsonDocument.Parse(json).RootElement.TryGetProperty("name", out _) &&
                JsonSerializer.Deserialize<TranscriptRevision>(json, TranscriptFiles.Json)?.RevisionId == revision.RevisionId,
                "revision.json 的结构变了，旧版读取器会拒绝。");
            M3TranscriptTests.Need(TranscriptService.Load(meeting, revision.RevisionId).Name == revision.Name, "重新读取丢失名称。");
        }
        M3TranscriptTests.Need(TranscriptService.ListNames(meeting).Order(StringComparer.Ordinal)
            .SequenceEqual(["ggml-base", "ggml-base 02", "手动导入", "手动导入02", "手动导入03"], StringComparer.Ordinal), "名称列表不完整。");
        // A revision saved before M3.2 has no name file: its name comes from its provenance.
        File.Delete(Path.Combine(Folder(meeting, second), "name.json"));
        var legacy = TranscriptService.Load(meeting, second.RevisionId);
        M3TranscriptTests.Need(legacy.Name is null && TranscriptService.DisplayName(legacy) == "手动导入" &&
            TranscriptService.ListNames(meeting).Count(name => name == "手动导入") == 2, "旧版字幕没有按来源显示名称。");
        var legacyReview = TranscriptService.CreateEditedRevision(meeting, model.RevisionId,
            model.Segments.Select((s, i) => i == 0 ? s with { Text = "改" } : s).ToArray());
        M3TranscriptTests.Need(legacyReview.Name is null && !File.Exists(Path.Combine(Folder(meeting, legacyReview), "name.json")) &&
            TranscriptService.DisplayName(legacyReview) == "ggml-base · 修订" && TranscriptService.DisplayName(legacyReview, "Revision") == "ggml-base · Revision",
            "未命名的修订没有沿用旧标签。");
        // A damaged name file costs only the name.
        File.WriteAllText(Path.Combine(Folder(meeting, third), "name.json"), "{\"schemaVersion\":1,\"name\":\"\\u0001\"}");
        M3TranscriptTests.Need(TranscriptService.Load(meeting, third.RevisionId).Name is null && TranscriptService.ListRevisions(meeting).Count == 6,
            "损坏的名称文件让字幕无法读取。");
        M3TranscriptTests.Reject(() => TranscriptService.Import(new(meeting, "names", 10000, input, IsSynthetic: true, SubtitleName: "两行\n名称")));
        M3TranscriptTests.Reject(() => TranscriptService.Import(new(meeting, "names", 10000, input, IsSynthetic: true, SubtitleName: new string('名', 101))));
    }

    private static void NumberingRule()
    {
        string[] taken = ["手动导入", "手动导入02", "Manual import", "IPO2025", "large-v3", "Q3 call 12", "Report 07", "base (multilingual)"];
        (string Request, string Expected)[] cases =
        [
            ("新名称", "新名称"), ("手动导入", "手动导入03"), ("手动导入02", "手动导入03"), ("  手动导入  ", "手动导入03"),
            ("manual IMPORT", "manual IMPORT 02"), ("IPO2025", "IPO2025 02"), ("large-v3", "large-v3 02"),
            ("Q3 call 12", "Q3 call 13"), ("report 07", "report 08"), ("base (multilingual)", "base (multilingual) 02")
        ];
        foreach (var (request, expected) in cases)
        {
            string actual = TranscriptService.UniqueName(request, taken);
            M3TranscriptTests.Need(actual == expected, $"“{request}”编号为“{actual}”，应为“{expected}”。");
        }
        string longName = new('长', 100);
        string numbered = TranscriptService.UniqueName(longName, [longName]);
        M3TranscriptTests.Need(numbered.Length == 100 && numbered.EndsWith("02", StringComparison.Ordinal), "满长名称编号后超长。");
        var many = Enumerable.Range(2, 98).Select(n => "字幕" + n.ToString("00")).Append("字幕").ToArray();
        M3TranscriptTests.Need(TranscriptService.UniqueName("字幕", many) == "字幕100", "编号到 99 之后没有继续。");
        M3TranscriptTests.Reject(() => TranscriptService.UniqueName("", taken));
    }

    private static void Overwrite(string root)
    {
        var (meeting, parent) = Fixture(root, "overwrite", "业绩会纪要");
        string folder = Folder(meeting, parent);
        string source = Path.Combine(meeting, parent.OriginalFile.Replace('/', Path.DirectorySeparatorChar));
        string sourceHash = M3TranscriptTests.Hash(source), nameHash = M3TranscriptTests.Hash(Path.Combine(folder, "name.json"));
        var draft = new TranscriptRevisionDraft(parent);
        draft.Set(parent.Segments[0], "第一句已改", "00:00:01.000", "00:00:02.500");
        var saved = TranscriptService.OverwriteRevision(meeting, parent, draft.BuildSegments());
        var reread = TranscriptService.Load(meeting, parent.RevisionId);
        M3TranscriptTests.Need(saved.RevisionId == parent.RevisionId && reread.Segments[0] is { Text: "第一句已改", StartMs: 1000, EndMs: 2500, TimestampQuality: "approximate" } &&
            reread.Segments[1] == parent.Segments[1] && reread.ImportedAt == parent.ImportedAt && reread.Name == "业绩会纪要" &&
            reread.ParentRevisionId is null && reread.OriginalSha256 == parent.OriginalSha256 && TranscriptService.ListRevisions(meeting).Count == 1,
            "保存没有只改这一份字幕的文字和时间。");
        M3TranscriptTests.Need(M3TranscriptTests.Hash(source) == sourceHash && M3TranscriptTests.Hash(Path.Combine(folder, "name.json")) == nameHash &&
            Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(["name.json", "original.srt", "revision.json"], StringComparer.Ordinal),
            "保存改动了导入原稿或名称，或留下临时文件。");
        // The base the edits started from is stale now: a second save from it is refused and nothing changes.
        string current = File.ReadAllText(Path.Combine(folder, "revision.json"));
        M3TranscriptTests.Reject(() => TranscriptService.OverwriteRevision(meeting, parent, parent.Segments.Select((s, i) => i == 1 ? s with { Text = "过期" } : s).ToArray()));
        M3TranscriptTests.Reject(() => TranscriptService.OverwriteRevision(meeting, reread, reread.Segments));
        M3TranscriptTests.Reject(() => TranscriptService.OverwriteRevision(meeting, reread, reread.Segments.Select((s, i) => i == 0 ? s with { SpeakerLabel = "A" } : s).ToArray()));
        M3TranscriptTests.Reject(() => TranscriptService.OverwriteRevision(meeting, reread, reread.Segments.Select((s, i) => i == 0 ? s with { StartMs = 900, TimestampQuality = "verified" } : s).ToArray()));
        M3TranscriptTests.Reject(() => TranscriptService.OverwriteRevision(meeting, reread, reread.Segments.Take(1).ToArray()));
        M3TranscriptTests.Need(File.ReadAllText(Path.Combine(folder, "revision.json")) == current, "被拒绝的保存仍写入了文件。");
        // Search and export read the saved text.
        M3TranscriptTests.Need(TranscriptService.Search(meeting, "已改").Count == 1 && TranscriptService.Search(meeting, "第一句已").Single().RevisionId == parent.RevisionId,
            "搜索仍是保存前的文字。");
        string exported = Path.Combine(root, "overwrite.srt");
        TranscriptSubtitleExporter.Export(meeting, parent.RevisionId, exported);
        M3TranscriptTests.Need(File.ReadAllText(exported).Contains("00:00:01,000 --> 00:00:02,500\n第一句已改") ||
            File.ReadAllText(exported).Contains("00:00:01,000 --> 00:00:02,500\r\n第一句已改"), "导出仍是保存前的字幕。");
    }

    private static void SaveAs(string root)
    {
        var (meeting, parent) = Fixture(root, "save-as");
        var copy = TranscriptService.CreateEditedRevision(meeting, parent.RevisionId, parent.Segments, name: "副本", expectedParent: parent);
        M3TranscriptTests.Need(copy.Name == "副本" && copy.ParentRevisionId == parent.RevisionId && copy.Segments.SequenceEqual(parent.Segments) &&
            TranscriptService.Load(meeting, copy.RevisionId).Name == "副本", "另存为没有生成同内容的命名副本。");
        var edited = parent.Segments.Select((s, i) => i == 1 ? s with { Text = "第二句另存" } : s).ToArray();
        var named = TranscriptService.CreateEditedRevision(meeting, copy.RevisionId, edited, name: " 校订版 ");
        M3TranscriptTests.Need(named.Name == "校订版" && TranscriptService.Load(meeting, copy.RevisionId).Segments[1].Text == "第二句",
            "另存为改动了来源字幕或没有去掉名称两端空格。");
        M3TranscriptTests.Reject(() => TranscriptService.CreateEditedRevision(meeting, parent.RevisionId, edited, name: "校订版"));
        M3TranscriptTests.Reject(() => TranscriptService.CreateEditedRevision(meeting, parent.RevisionId, edited, name: "手动导入"));
        M3TranscriptTests.Reject(() => TranscriptService.CreateEditedRevision(meeting, parent.RevisionId, edited, name: "校订版".ToUpperInvariant() + "\t"));
        M3TranscriptTests.Reject(() => TranscriptService.CreateEditedRevision(meeting, parent.RevisionId, edited, name: ""));
        // Without a name the earlier contract stands: an unchanged batch is refused.
        M3TranscriptTests.Reject(() => TranscriptService.CreateEditedRevision(meeting, parent.RevisionId, parent.Segments));
        // A base changed in the meantime is refused.
        var draft = new TranscriptRevisionDraft(parent);
        draft.Set(parent.Segments[0], "先保存的修改", "00:00:01.123", "00:00:02.456");
        TranscriptService.OverwriteRevision(meeting, parent, draft.BuildSegments());
        M3TranscriptTests.Reject(() => TranscriptService.CreateEditedRevision(meeting, parent.RevisionId, edited, name: "过期另存", expectedParent: parent));
        M3TranscriptTests.Need(TranscriptService.ListRevisions(meeting).Count == 3, "被拒绝的另存为留下了字幕。");
    }

    private static void Delete(string root)
    {
        var (meeting, import) = Fixture(root, "delete");
        var copy = TranscriptService.CreateEditedRevision(meeting, import.RevisionId,
            import.Segments.Select((s, i) => i == 0 ? s with { Text = "副本第一句" } : s).ToArray(), name: "副本");
        var copyOfCopy = TranscriptService.CreateEditedRevision(meeting, copy.RevisionId,
            copy.Segments.Select((s, i) => i == 1 ? s with { Text = "副本的副本第二句" } : s).ToArray(), name: "副本的副本");
        var other = TranscriptService.Import(new(meeting, "delete", 10000, Path.Combine(meeting, "input.srt"), IsSynthetic: true));
        string sourceHash = import.OriginalSha256;

        var result = TranscriptService.DeleteRevision(meeting, import.RevisionId);
        string retained = $"transcripts/original/source-{import.RevisionId}/original.srt";
        var left = TranscriptService.ListRevisions(meeting);
        M3TranscriptTests.Need(result is { MovedSourceFor: 2, FilesRemoved: true } && left.Count == 3 &&
            !Directory.Exists(Folder(meeting, import)) && left.Where(r => r.RevisionId != other.RevisionId).All(r => r.OriginalFile == retained && r.OriginalSha256 == sourceHash) &&
            TranscriptService.Load(meeting, copy.RevisionId).Name == "副本" && TranscriptService.Load(meeting, copyOfCopy.RevisionId).Segments[1].Text == "副本的副本第二句",
            "删除导入后，由它另存的字幕无法读取或丢失名称。");
        // Older readers list revisions by GUID folder name and check that a source lives under transcripts/original/.
        M3TranscriptTests.Need(Directory.GetDirectories(Path.Combine(meeting, "transcripts", "original")).Select(Path.GetFileName)
            .Count(name => !Guid.TryParseExact(name, "N", out _)) == 1 && JsonSerializer.Deserialize<TranscriptRevision>(
                File.ReadAllText(Path.Combine(Folder(meeting, copy), "revision.json")), TranscriptFiles.Json)!.OriginalFile.StartsWith("transcripts/original/", StringComparison.Ordinal),
            "保留的原稿副本会被旧版读取器当作字幕，或位置不被旧版接受。");
        string exported = Path.Combine(root, "delete-copy.srt");
        TranscriptSubtitleExporter.Export(meeting, copyOfCopy.RevisionId, exported);
        M3TranscriptTests.Need(File.ReadAllText(exported).Contains("副本的副本第二句") && TranscriptService.Search(meeting, "副本第一句").Count == 2,
            "删除导入后，副本不能导出或搜索。");
        M3TranscriptTests.Reject(() => TranscriptService.DeleteRevision(meeting, import.RevisionId));
        M3TranscriptTests.Reject(() => TranscriptService.DeleteRevision(meeting, "not-a-revision"));

        TranscriptService.DeleteRevision(meeting, copy.RevisionId);
        M3TranscriptTests.Need(Directory.Exists(Path.Combine(meeting, "transcripts", "original", "source-" + import.RevisionId)) &&
            TranscriptService.ListRevisions(meeting).Count == 2, "仍被使用的原稿副本被删除了。");
        TranscriptService.DeleteRevision(meeting, copyOfCopy.RevisionId);
        M3TranscriptTests.Need(!Directory.Exists(Path.Combine(meeting, "transcripts", "original", "source-" + import.RevisionId)) &&
            TranscriptService.ListRevisions(meeting).Single().RevisionId == other.RevisionId, "不再使用的原稿副本没有清理。");
        TranscriptService.DeleteRevision(meeting, other.RevisionId);
        M3TranscriptTests.Need(TranscriptService.ListRevisions(meeting).Count == 0 &&
            !Directory.EnumerateFileSystemEntries(Path.Combine(meeting, "transcripts", ".deleted")).Any() &&
            !Directory.EnumerateFileSystemEntries(Path.Combine(meeting, "transcripts", "original")).Any() &&
            File.Exists(Path.Combine(meeting, "meeting.json")) && File.Exists(Path.Combine(meeting, "input.srt")),
            "删除留下了文件，或删到了字幕以外的内容。");
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace ProjectEcho.Core.Transcription;

/// <summary>
/// What one recognition run asks of whisper-cli for word-level time (M3.3): the DTW preset and its flags, or why DTW
/// is not used. DTW needs flash attention off; whisper.cpp turns DTW off by itself while flash attention is on.
/// </summary>
internal sealed record WhisperDtwPlan(bool Requested, string? Preset, IReadOnlyList<string> Arguments, string Reason)
{
    public bool Applied => Arguments.Count > 0;
}

internal static class WhisperDtwSupport
{
    // One help probe per executable content: the same file always prints the same options.
    private static readonly ConcurrentDictionary<string, HelpOptions> Probed = new(StringComparer.OrdinalIgnoreCase);

    internal sealed record HelpOptions(bool Dtw, bool NoFlashAttention, bool FlashAttentionDefaultOn, string? Failure);

    internal static async Task<WhisperDtwPlan> PlanAsync(bool requested, string? preset, string executable, string executableSha256,
        CancellationToken token)
    {
        if (!requested) return new(false, null, [], "词级时间开关已关闭；字幕与词时间按模型 token 时间。");
        if (preset is null) return new(true, null, [], "未能从模型文件认出官方 Whisper 模型结构，未启用 DTW；词时间按模型 token 时间。");
        if (!Probed.TryGetValue(executableSha256, out var options))
        {
            options = await ProbeAsync(executable, token).ConfigureAwait(false);
            if (options.Failure is null) Probed[executableSha256] = options;
        }
        if (options.Failure is { } failure) return new(true, preset, [], "未能读取识别程序的参数说明（" + failure + "），未启用 DTW；词时间按模型 token 时间。");
        if (!options.Dtw) return new(true, preset, [], "所选识别程序不支持 DTW，词时间按模型 token 时间。");
        if (options.NoFlashAttention) return new(true, preset, ["-dtw", preset, "-nfa"], "已启用 DTW（" + preset + "），并按 DTW 要求关闭 flash attention。");
        if (options.FlashAttentionDefaultOn) return new(true, preset, [], "所选识别程序默认开启 flash attention 且不能关闭，DTW 无法生效；词时间按模型 token 时间。");
        return new(true, preset, ["-dtw", preset], "已启用 DTW（" + preset + "）。");
    }

    internal static HelpOptions Parse(string help)
    {
        bool dtw = false, noFlash = false, flashOn = false;
        foreach (string raw in help.Split('\n'))
        {
            string line = raw.Trim();
            var words = line.Split([' ', '\t', ',', '\r'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Contains("--dtw") || words.Contains("-dtw")) dtw = true;
            if (words.Contains("--no-flash-attn") || words.Contains("-nfa")) noFlash = true;
            if ((words.Contains("--flash-attn") || words.Contains("-fa")) && line.Contains("[true", StringComparison.OrdinalIgnoreCase)) flashOn = true;
        }
        return new(dtw, noFlash, flashOn, null);
    }

    private static async Task<HelpOptions> ProbeAsync(string executable, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("--help");
        WhisperChild? child = null;
        try
        {
            child = WhisperChild.Start(start);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            Task<string> output = Read(child.Output, limit.Token), error = Read(child.Error, limit.Token);
            try { await Task.WhenAll(output, error, child.Process.WaitForExitAsync(limit.Token)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(false, false, false, "超时"); }
            return Parse(await output.ConfigureAwait(false) + "\n" + await error.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or InvalidDataException)
        { return new(false, false, false, ex.GetType().Name); }
        finally
        {
            if (child is not null)
            {
                try { if (!child.Process.HasExited) child.Process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                child.Dispose();
            }
        }
    }

    // A whisper-cli help page is a few kilobytes; keep at most 256 Ki characters of anything longer.
    private static async Task<string> Read(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder(); var buffer = new char[4096]; int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            if (text.Length < 256 * 1024) text.Append(buffer, 0, read);
        return text.ToString();
    }
}

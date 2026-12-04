using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ProjectEcho.Core.Transcription;

/// <summary>Optional, user-configured whisper.cpp CLI. Never downloads a model or executable.</summary>
public static class WhisperTranscriber
{
    private sealed record ModelDigest(LocalFileStamp Stamp, string Hash);
    private static ModelDigest? lastModel;
    public const string VerifiedCliSource = "https://github.com/ggml-org/whisper.cpp/blob/b5130/examples/cli/cli.cpp";
    public const string VerifiedForkCliSource = "https://github.com/lemonade-sdk/whisper.cpp-rocm/blob/v1.8.4/examples/cli/cli.cpp";

    public static WhisperReadiness Inspect(WhisperConfiguration? configuration)
    {
        if (configuration is null || string.IsNullOrWhiteSpace(configuration.ExecutablePath) || string.IsNullOrWhiteSpace(configuration.ModelPath))
            return new(false, "尚未配置本地 whisper.cpp 或模型；可正常录音、导出及导入转写。");
        try
        {
            string executable = TranscriptFiles.LocalPath(configuration.ExecutablePath), model = TranscriptFiles.LocalPath(configuration.ModelPath);
            if (!File.Exists(executable) || !File.Exists(model)) return new(false, "本地程序或模型文件不存在；不会自动下载。");
            if (!string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase)) return new(false, "请选择已信任的 whisper-cli.exe，不能运行脚本或命令行包装器。");
            if (new FileInfo(executable).Length == 0 || new FileInfo(model).Length == 0) return new(false, "程序或模型文件为空。");
            if (!configuration.ModelLicenseAcknowledged) return new(false, "请先确认所选本地模型的来源与许可。");
            if (configuration.Threads is < 1 or > 64 || configuration.Language is null || configuration.Language.Length is < 2 or > 16 ||
                configuration.Language.Any(c => c is not (>= 'a' and <= 'z') and not '-')) return new(false, "语言或 CPU 线程设置无效。");
            // ExpectedModelSha256 is legacy configuration only. M3D no longer compares a
            // user-supplied model digest; input/original audio integrity remains mandatory.
            if (!Enum.IsDefined(configuration.Hardware) || configuration.GpuDeviceIndex is < 0 or > 63)
                return new(false, "硬件模式或 GPU 设备编号无效；编号须为 0–63。");
            if (configuration.InitialPrompt?.Length > 4000 || configuration.InitialPrompt?.Contains('\0') == true)
                return new(false, "初始提示词不能超过 4000 字符或包含空字符；模型会按其上下文 token 上限截取。");
            if (configuration.ModelName?.Length > 200) return new(false, "模型显示名称不能超过 200 字符。");
            string hardware = configuration.Hardware switch
            {
                LocalTranscriptionHardware.Cpu => "CPU",
                LocalTranscriptionHardware.Auto => "自动硬件（允许 CPU 回退）",
                LocalTranscriptionHardware.Vulkan => "Vulkan（需所选程序包含 Vulkan 后端，运行时确认）",
                _ => "CUDA（需所选程序包含 CUDA 后端，运行时确认）"
            };
            return new(true, $"本地文件已配置；以独立进程运行。硬件：{hardware}。模型兼容性与准确率待实际验证。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { return new(false, ex.Message); }
    }

    public static async Task<WhisperRunResult> RunAsync(WhisperRequest request, CancellationToken cancellationToken = default,
        IProgress<LocalTranscriptionProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        string meeting = TranscriptFiles.Meeting(request.MeetingDirectory);
        TranscriptFiles.ValidateIdentity(request.MeetingId, request.MeetingDurationMs);
        var readiness = Inspect(request.Configuration);
        if (!readiness.Ready) return new("NotConfigured", "", 0, null, readiness.Message);
        string wavePath = TranscriptFiles.LocalPath(request.WavePath);
        if (!wavePath.StartsWith(meeting.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !TranscriptFiles.IsHash(request.ExpectedWaveSha256))
            throw new InvalidDataException("ASR 仅接受会议目录内、带预期 SHA-256 的已保存 16 kHz mono PCM16 派生 WAV。");
        string attempts = TranscriptFiles.Inside(meeting, "transcripts/asr"); Directory.CreateDirectory(attempts);
        string attempt = TranscriptFiles.Inside(attempts, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(attempt);
        var timer = Stopwatch.StartNew(); string status = "Failed", message = "", modelHash = "", executableHash = "", waveHash = "", priorityNote = "";
        int? exitCode = null; TranscriptRevision? revision = null; Process? process = null;
        WhisperChild? child = null; bool modelHashReused = false;
        // M3.3 word-level time: what was asked of whisper-cli and what came back.
        string? modelPreset = null; WhisperDtwPlan? dtw = null; WhisperWordTimeline? timeline = null; SpeechEnergy? energy = null;
        string? wordsFile = null, wordsSha256 = null, wordsIssue = null;
        var hardwareParser = new WhisperHardwareParser(request.Configuration.Hardware);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new(LocalTranscriptionStage.Validating));
            using var model = TranscriptFiles.ReadLock(request.Configuration.ModelPath);
            using var executable = TranscriptFiles.ReadLock(request.Configuration.ExecutablePath);
            using var wave = TranscriptFiles.ReadLock(wavePath);
            var stamp = LocalFileStamp.Read(model);
            var cached = Volatile.Read(ref lastModel);
            if (stamp is { } current && cached?.Stamp == current)
            { modelHash = cached.Hash; modelHashReused = true; }
            else
            {
                modelHash = TranscriptFiles.Hash(model, cancellationToken);
                if (stamp is { } identity) Volatile.Write(ref lastModel, new(identity, modelHash));
            }
            executableHash = TranscriptFiles.Hash(executable, cancellationToken); waveHash = TranscriptFiles.Hash(wave, cancellationToken);
            if (!string.Equals(waveHash, request.ExpectedWaveSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("ASR 输入 WAV 哈希改变。");
            if (request.Configuration.WordTimestamps) modelPreset = WhisperModelPreset.Read(model, Path.GetFileName(request.Configuration.ModelPath));
            // The 16 kHz copy is deleted after recognition: its loudness is read now, in the same pass as the validation.
            bool digitalSilence = ValidateWave(wave, request.MeetingDurationMs, cancellationToken, out energy);
            if (digitalSilence)
            {
                status = "NoSpeech"; message = "输入 PCM 全为数字零，未调用模型且未生成文字。该检查不代表其他安静片段已通过语音识别验收。";
            }
            else
            {
                dtw = await WhisperDtwSupport.PlanAsync(request.Configuration.WordTimestamps, modelPreset,
                    TranscriptFiles.LocalPath(request.Configuration.ExecutablePath), executableHash, cancellationToken).ConfigureAwait(false);
                string outputBase = TranscriptFiles.Inside(attempt, "whisper-output");
                var start = new ProcessStartInfo(TranscriptFiles.LocalPath(request.Configuration.ExecutablePath))
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = attempt,
                    RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                // -pp is print-progress (-p means processors). Both checked CLI contracts report progress at seek/window
                // boundaries, not model loading, encoding, or every token. Do not split audio or
                // alter decoding/context merely to make its percentage look smoother.
                foreach (string argument in new[] { "-m", TranscriptFiles.LocalPath(request.Configuration.ModelPath), "-f", wavePath,
                    "-l", request.Configuration.Language, "-t", request.Configuration.Threads.ToString(CultureInfo.InvariantCulture),
                    "-pp", "-osrt", "-otxt", "-ojf", "-of", outputBase }) start.ArgumentList.Add(argument);
                if (request.Configuration.Hardware == LocalTranscriptionHardware.Cpu) start.ArgumentList.Add("-ng");
                else
                {
                    start.ArgumentList.Add("-dev");
                    start.ArgumentList.Add(request.Configuration.GpuDeviceIndex.ToString(CultureInfo.InvariantCulture));
                }
                if (!string.IsNullOrWhiteSpace(request.Configuration.InitialPrompt))
                {
                    start.ArgumentList.Add("--prompt");
                    start.ArgumentList.Add(request.Configuration.InitialPrompt);
                }
                foreach (string argument in dtw.Arguments) start.ArgumentList.Add(argument);
                child = WhisperChild.Start(start);
                process = child.Process;
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; priorityNote = "BelowNormal"; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                { priorityNote = "无法设置较低优先级：" + ex.Message; }
                using var timeout = new CancellationTokenSource(TimeSpan.FromHours(24));
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                using var stopRegistration = stop.Token.Register(() => Kill(process));
                progress?.Report(new(LocalTranscriptionStage.LoadingModel));
                var progressParser = new WhisperProgressParser(
                    value => progress?.Report(new(LocalTranscriptionStage.Recognizing, value)),
                    stage => progress?.Report(new(stage)));
                Task stdout = CaptureOutput(child.Output, TranscriptFiles.Inside(attempt, "stdout.txt"), process, stop.Token);
                Task stderr = CaptureOutput(child.Error, TranscriptFiles.Inside(attempt, "stderr.txt"), process, stop.Token, progressParser, hardwareParser);
                try { await Task.WhenAll(process.WaitForExitAsync(stop.Token), stdout, stderr).ConfigureAwait(false); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                { throw new TimeoutException("本地转写超过 24 小时，已停止独立进程。可调整配置后重试。"); }
                cancellationToken.ThrowIfCancellationRequested(); exitCode = process.ExitCode;
                if (exitCode != 0) throw new InvalidDataException($"whisper.cpp 返回错误码 {exitCode}，原始输出保留；录音与导出不受影响。");
                hardwareParser.EnsureRequestedBackend();
                progress?.Report(new(LocalTranscriptionStage.Saving));
                string srt = outputBase + ".srt";
                if (!File.Exists(srt)) throw new InvalidDataException("转写进程成功退出但缺少 SRT 输出，未伪造转写。");
                byte[] resultBytes = TranscriptFiles.ReadBounded(srt, cancellationToken);
                if (string.IsNullOrWhiteSpace(TranscriptFiles.Decode(resultBytes)))
                { status = "NoSpeech"; message = "模型未返回字幕；原始输出保留，不能据此保证录音没有讲话。"; }
                else
                {
                    // Word times for both the subtitles and the word-level JSON, built once while the audio still exists and
                    // checked against the SRT cues the subtitles are imported from. They are optional: whatever goes wrong
                    // with them (other than cancelling) leaves the subtitles to the rule before M3.3 and is reported.
                    try
                    {
                        var json = WhisperTokenJson.Parse(TranscriptFiles.ReadBounded(outputBase + ".json", cancellationToken, WhisperTokenJson.MaximumBytes), cancellationToken);
                        var cues = TranscriptParser.Parse(resultBytes, ".srt", request.MeetingId, []);
                        timeline = WhisperWordTimeline.Build(json, cues, dtw.Applied && json.HasDtw, energy, request.MeetingDurationMs, cancellationToken);
                        if (timeline.WordCount == 0) wordsIssue = "这次识别没有可核对的词级时间（token 与文字对不上或时间无效）。";
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { timeline = null; wordsIssue = "未取得词级时间：" + ex.Message; }
                    string modelName = request.Configuration.ModelName ?? Path.GetFileName(request.Configuration.ModelPath);
                    revision = TranscriptService.ImportWhisperTimed(new(meeting, request.MeetingId, request.MeetingDurationMs, srt,
                        "whisper.cpp（本地，待人工校对）", modelName, IsSynthetic: request.IsSynthetic), outputBase + ".json", timeline, cancellationToken);
                    if (timeline is { WordCount: > 0 })
                    {
                        // The subtitle is published: nothing about the optional word file may turn this run into a failure. A
                        // missing word file only means the export rebuilds it without the audio onset. Its hash in
                        // attempt.json lets the export tell this file from a changed one.
                        try
                        {
                            byte[] words = WhisperWordDocument.Write(timeline, new(request.MeetingId, revision.RevisionId, Path.GetFileName(attempt), modelName,
                                request.Configuration.Language, timeline.TimeSource == "token-offsets" ? null : modelPreset, RebuiltLater: false));
                            TranscriptFiles.WriteNew(TranscriptFiles.Inside(attempt, WhisperWordExporter.WordsFileName), words);
                            wordsFile = WhisperWordExporter.WordsFileName; wordsSha256 = TranscriptFiles.Hash(words);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        { wordsIssue = "词级时间文件未保存：" + ex.Message; }
                    }
                    status = "Succeeded";
                    message = (timeline?.TimeSource is "dtw" or "mixed"
                        ? "本地转写已保存独立原稿；按句末标点及 DTW 词级时间分句" : "本地转写已保存独立原稿；按句末标点及可用 token 时间分句") +
                        (timeline?.WordsWithOnset > 0 ? "，字幕开始时间按音量移到开口处" : "") +
                        "，时间仍为 approximate，文字需人工核对。" + hardwareParser.Describe();
                    int untimedCount = revision.Segments.Count(segment => segment.StartMs is null);
                    if (untimedCount > 0)
                        message = $"文字已完整保存；{untimedCount} 个片段时间待校对，不能定位回听。其余有时间片段可正常回听；可导出 TXT 全文，" +
                            "本版暂不能导出 SRT/VTT，以免丢失无时间文字。" + hardwareParser.Describe();
                    foreach (string warning in revision.Warnings.Where(value => value.StartsWith("Whisper 尾端时间", StringComparison.Ordinal)))
                        message += "\n" + warning;
                    var overrunWarnings = revision.Warnings.Where(value => value.StartsWith(WhisperOverrunTimestamp.DiagnosticPrefix, StringComparison.Ordinal)).ToArray();
                    foreach (string warning in overrunWarnings.Take(20)) message += "\n" + warning;
                    if (overrunWarnings.Length > 20) message += "\n其余越界时间诊断保存在本版原稿和本次 attempt.json，全部原始字幕仍保留。";
                    var zeroWarnings = revision.Warnings.Where(value => value.StartsWith("Whisper 零时长片段", StringComparison.Ordinal)).ToArray();
                    foreach (string warning in zeroWarnings.Take(20)) message += "\n" + warning;
                    if (zeroWarnings.Length > 20) message += "\n其余零时长诊断保存在本版原稿和本次 attempt.json，全部原始字幕仍保留。";
                    if (dtw.Requested && !(dtw.Applied && timeline?.Json.HasDtw == true))
                        message += "\n" + (dtw.Applied ? "识别程序没有返回 DTW 时间，词时间按模型 token 时间。" : dtw.Reason);
                    if (timeline is { WordCount: > 0, SegmentsWithoutWords: > 0 and var missing })
                        message += $"\n{missing} 段没有可核对的词级时间，导出的词级时间里这些段只有文字。";
                    if (wordsIssue is not null) message += "\n" + wordsIssue;
                }
            }
        }
        catch (OperationCanceledException) { Kill(process); status = "Cancelled"; message = "本地转写已取消；原始音频、已有转写和本次原始输出保留，可重试。"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or TimeoutException)
        { Kill(process); status = "Failed"; message = ex.Message; }
        finally
        {
            if (process is not null)
            {
                Kill(process);
                try { if (!process.HasExited) await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { message += "；进程退出确认失败：" + ex.Message; status = "Failed"; }
                child?.Dispose();
            }
            timer.Stop();
            TranscriptFiles.WriteJsonNew(TranscriptFiles.Inside(attempt, "attempt.json"), new
            {
                schemaVersion = "m3-whisper-attempt-2", request.IsSynthetic, request.MeetingId,
                importedAt = DateTimeOffset.UtcNow, status, elapsedMilliseconds = timer.ElapsedMilliseconds,
                provider = "whisper.cpp", modelName = request.Configuration.ModelName ?? Path.GetFileName(request.Configuration.ModelPath),
                modelSha256 = modelHash, modelHashReused, executableSha256 = executableHash, inputWaveSha256 = waveHash,
                request.Configuration.Language, request.Configuration.Threads,
                cpuOnly = request.Configuration.Hardware == LocalTranscriptionHardware.Cpu,
                requestedHardware = request.Configuration.Hardware.ToString(), request.Configuration.GpuDeviceIndex,
                request.Configuration.InitialPrompt, actualGpuBackend = hardwareParser.ActualGpuBackend,
                hardwareEvidence = hardwareParser.Evidence, hardwarePolicy = WhisperHardwareParser.Policy,
                modelHashPolicy = "audit-only-no-expected-comparison", maxSegmentLength = 0,
                fullTokenJson = true, subtitleSegmentation = WhisperSentenceSegmenter.Policy, priorityNote,
                timestampBoundaryPolicy = WhisperTimestampBoundary.Policy,
                // Keep the former field recognizable to local diagnostic readers; v2 applies to every cue.
                finalCueTimestampPolicy = WhisperOverrunTimestamp.Policy,
                outOfRangeTimestampPolicy = WhisperOverrunTimestamp.Policy,
                zeroDurationPolicy = WhisperZeroDurationTimestamp.Policy, request.MeetingDurationMs,
                transcriptWarnings = revision?.Warnings,
                modelLicenseAcknowledged = request.Configuration.ModelLicenseAcknowledged,
                // These are adapter-contract references, not the identity/version of the chosen
                // executable. In particular, the Lemonade build is not a ggml-org b5130 binary.
                cliArgumentContractSources = new[] { VerifiedCliSource, VerifiedForkCliSource },
                hardwareDiagnosticContractSources = new[]
                {
                    "https://github.com/ggml-org/whisper.cpp/blob/b5130/src/whisper.cpp",
                    "https://github.com/lemonade-sdk/whisper.cpp-rocm/blob/v1.8.4/src/whisper.cpp"
                },
                adapterContractCheckedAt = "2026-10-01", executableVersion = "NotProbed", executableBuilder = "NotProbed",
                binaryIdentityPolicy = "executable-sha256-not-inferred-from-adapter-contract", printProgress = true,
                progressPolicy = WhisperProgressParser.Policy, progressMeaning = "engine_seek_window_not_task_time", exitCode,
                // M3.3: optional readers only; older builds skip these fields.
                wordTimestamps = new
                {
                    requested = request.Configuration.WordTimestamps, modelPreset, dtwArguments = dtw?.Arguments, dtwApplied = dtw?.Applied,
                    dtwNote = dtw?.Reason, dtwTimesReturned = timeline?.Json.HasDtw, timeSource = timeline?.TimeSource,
                    speechOnsetFromAudio = timeline?.OnsetFromAudio, words = timeline?.WordCount,
                    wordsStartingAtSpeechOnset = timeline?.WordsWithOnset, segmentsWithoutDtw = timeline?.SegmentsWithoutDtw,
                    segmentsWithoutWords = timeline?.SegmentsWithoutWords, wordsFile, wordsSha256, wordsIssue,
                    wordPolicy = WhisperWordTimeline.Policy, onsetPolicy = SpeechEnergy.Policy,
                    subtitleTimePolicy = WhisperSentenceSegmenter.WordTimePolicy
                },
                revisionId = revision?.RevisionId, message
            });
        }
        return new(status, attempt, timer.ElapsedMilliseconds, revision, message);
    }

    private static async Task CaptureOutput(StreamReader reader, string outputPath, Process process, CancellationToken token,
        WhisperProgressParser? progressParser = null, WhisperHardwareParser? hardwareParser = null)
    {
        try
        {
            using var file = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(file, new UTF8Encoding(false));
            var buffer = new char[4096]; long count = 0; int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                count += read;
                if (count > 2 * 1024 * 1024) throw new InvalidDataException("转写进程诊断输出超过 2 Mi 字符，已停止进程并保留此前输出。");
                await writer.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                hardwareParser?.Append(buffer.AsSpan(0, read));
                progressParser?.Append(buffer.AsSpan(0, read));
            }
            progressParser?.Complete();
            hardwareParser?.Complete();
        }
        catch { Kill(process); throw; }
    }

    private static void Kill(Process? process)
    {
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static bool ValidateWave(Stream stream, long durationMs, CancellationToken token, out SpeechEnergy? energy)
    {
        energy = null;
        stream.Position = 0;
        using var reader = new BinaryReader(stream, Encoding.ASCII, true);
        string kind = Encoding.ASCII.GetString(reader.ReadBytes(4)); uint riffLength = reader.ReadUInt32();
        if (kind is not ("RIFF" or "RF64") || Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE")
            throw new InvalidDataException("ASR 输入不是 WAV/RF64。");
        if (kind == "RIFF" && riffLength + 8L != stream.Length) throw new InvalidDataException("WAV 容器长度不完整。");
        long? rfDataLength = null; long dataOffset = -1, dataLength = 0; bool format = false;
        while (stream.Position + 8 <= stream.Length)
        {
            token.ThrowIfCancellationRequested(); string chunk = Encoding.ASCII.GetString(reader.ReadBytes(4)); long size = reader.ReadUInt32(); long body = stream.Position;
            if (chunk == "ds64" && kind == "RF64")
            {
                if (size < 28 || size > stream.Length - body) throw new InvalidDataException("RF64 ds64 无效。");
                ulong total = reader.ReadUInt64(), bytes = reader.ReadUInt64();
                if (total != (ulong)(stream.Length - 8) || bytes > long.MaxValue) throw new InvalidDataException("RF64 长度无效。");
                rfDataLength = (long)bytes;
            }
            if (chunk == "data" && size == uint.MaxValue) size = rfDataLength ?? throw new InvalidDataException("RF64 缺少 ds64。");
            if (size < 0 || size > stream.Length - body) throw new InvalidDataException("WAV 块长度越界。");
            if (chunk == "fmt ")
            {
                if (format || size < 16) throw new InvalidDataException("WAV fmt 不完整或重复。");
                ushort tag = reader.ReadUInt16(), channels = reader.ReadUInt16(); uint rate = reader.ReadUInt32(), byteRate = reader.ReadUInt32();
                ushort align = reader.ReadUInt16(), bits = reader.ReadUInt16();
                if (tag != 1 || channels != 1 || rate != 16000 || byteRate != 32000 || align != 2 || bits != 16)
                    throw new InvalidDataException("whisper.cpp 适配器要求预先生成 16 kHz、mono、PCM16 WAV；不得直接输入 48 kHz 混音。");
                format = true;
            }
            if (chunk == "data")
            {
                if (dataOffset >= 0 || size == 0 || (size & 1) != 0) throw new InvalidDataException("WAV data 无效或重复。");
                dataOffset = body; dataLength = size;
            }
            long next = checked(body + size + (size & 1));
            if (next > stream.Length) throw new InvalidDataException("WAV 块缺少必要对齐字节。");
            stream.Position = next;
        }
        if (stream.Position != stream.Length || !format || dataOffset < 0 || Math.Abs(dataLength * 1000m / 32000 - durationMs) > 1)
            throw new InvalidDataException("ASR WAV 时长与完整会话不符或缺少必要块。");
        bool allZero = true; stream.Position = dataOffset; var buffer = new byte[65536]; long remaining = dataLength;
        var levels = SpeechEnergy.Builder.Fits(dataLength) ? new SpeechEnergy.Builder(dataLength) : null;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested(); int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0) throw new EndOfStreamException("ASR WAV 被截断。");
            if (buffer.AsSpan(0, read).IndexOfAnyExcept((byte)0) >= 0) allZero = false;
            levels?.Add(buffer.AsSpan(0, read));
            remaining -= read;
        }
        energy = levels?.Complete();
        stream.Position = 0; return allZero;
    }
}

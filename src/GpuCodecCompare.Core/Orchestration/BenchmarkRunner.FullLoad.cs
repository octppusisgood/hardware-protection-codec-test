using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.Core.Orchestration;

public sealed partial class BenchmarkRunner
{
    private sealed record Trial(BenchCellResult Data, int Enc, int Dec, double E, double D, bool Stable)
    {
        public double? Watts => Data.PowerIssue.Length == 0 && Data.PowerSamples.Count >= 3
            ? Data.PowerSamples.Average() : null;
    }

    private async Task<(double? IdleWatts, string Source, string Reason)> IdleAsync(
        GpuTargetInfo target, BenchOptions opts, CancellationToken ct)
    {
        bool precise = opts.SpeedTier == BenchSpeedTier.Precision;
        if (!opts.StressTest)
            return await _powerService.MeasureIdleBaselineAsync(target, opts.EnablePowerSampling, ct, precise);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(precise ? 30 : 15));
        try
        {
            return await _powerService.MeasureIdleBaselineAsync(target, opts.EnablePowerSampling, timeout.Token,
                precise, precise ? 10 : 5);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "", "待机功耗未稳定");
        }
        finally { _powerService.SetLivePaused(true); }
    }

    private async Task MeasureFullLoadAsync(ICodecBenchEngine engine, BenchCellResult cell,
        BenchOptions opts, string? source, Action<string>? log, CancellationToken ct,
        Action<BenchCellResult>? refresh, IReadOnlyList<BenchCellResult>? suite)
    {
        bool precise = opts.SpeedTier == BenchSpeedTier.Precision;
        var encSpec = cell.NewRound(1, CodecDirection.Encode);
        var decSpec = cell.NewRound(1, CodecDirection.Decode);
        encSpec.HwEngineCount = cell.Target.GetDetectedEngineCount(CodecDirection.Encode);
        decSpec.HwEngineCount = cell.Target.GetDetectedEngineCount(CodecDirection.Decode);
        int maxE = cell.Direction == CodecDirection.Decode ? 0 : StreamLimit(encSpec);
        int maxD = cell.Direction == CodecDirection.Encode ? 0 : StreamLimit(decSpec);
        // Separate FFmpeg instances own independent probe caches during simultaneous work.
        ICodecBenchEngine encoder = cell.Combined && opts.EngineMode == BenchEngineMode.Ffmpeg
            ? new FfmpegCodecEngine(_locator, _sourceManager) : engine;
        string issue = "";
        CellRunState failure = CellRunState.Error;
        BenchCellResult? formatFailure = null;
        void Update(string message)
        {
            cell.ProgressText = message;
            refresh?.Invoke(cell);
        }
        void Fail(string reason)
        {
            cell.Supported = false;
            cell.State = cell.FormatVerified && formatFailure == null ? CellRunState.Error : failure;
            cell.Note = cell.FormatVerified && formatFailure == null ? $"测量未完成 · {reason}" : reason;
            cell.FullLoad = null;
            if (formatFailure?.FormatMismatch == true && failure == CellRunState.Unsupported)
            {
                cell.FormatMismatch = true;
                cell.OutputPixelFormat = formatFailure.OutputPixelFormat;
            }
        }

        async Task<Trial?> Run(int enc, int dec, bool probe)
        {
            ct.ThrowIfCancellationRequested();
            string title = $"{(probe ? "探测" : "正式测量")} " +
                (enc > 0 ? $"编 {enc} 路 " : "") + (dec > 0 ? $"解 {dec} 路" : "");
            Update(title + "\n启动中");
            if (!HasRoomForRound(cell, enc + dec, out var reason))
            {
                issue = reason;
                return null;
            }
            var data = cell.NewRound(enc + dec);
            if (!opts.EnablePowerSampling) data.PowerIssue = "未开启";
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(TimeSpan.FromSeconds(probe ? 90 : precise ? 165 : 120));
            using var window = new FullLoadWindow(enc > 0, dec > 0, probe, precise,
                () => _powerService.StartScopedCellPowerSampling(data, opts.EnablePowerSampling),
                s => cell.ProgressText = title + "\n" + s);
            data.Measurement = new(precise, opts.EnablePowerSampling) { FullLoadPower = window.RecordPower };

            async Task<BenchCellResult> Worker(bool encode, int count)
            {
                var part = (encode ? encSpec : decSpec).NewRound(count);
                part.Measurement = new(precise, false) { FullLoadObserver = frames => window.Observe(encode, frames), WorkerPids = data.Measurement.WorkerPids };
                try
                {
                    await (encode ? encoder : engine).RunCellAsync(part, opts.ForStreams(count),
                        encode ? null : source, msg => log?.Invoke(msg), stop.Token, null);
                    if (part.Supported && (!part.Measurement.Complete || part.ConcurrentStreams != count || part.Fps is not > 0))
                    {
                        part.State = CellRunState.Error;
                        part.Supported = false;
                        part.Note = "会话数不足或输出提前停止";
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    part.Supported = false;
                    part.State = CellRunState.Skipped;
                    part.Note = "测量超时或另一方向未完成";
                }
                catch (Exception ex)
                {
                    part.Supported = false;
                    part.State = CellRunState.Error;
                    part.Note = ex.Message;
                }
                if (!part.Supported) stop.Cancel();
                return part;
            }

            var jobs = new List<Task<BenchCellResult>>();
            if (enc > 0) jobs.Add(Worker(true, enc));
            if (dec > 0) jobs.Add(Worker(false, dec));
            var parts = await Task.WhenAll(jobs);
            ct.ThrowIfCancellationRequested();
            if (stop.IsCancellationRequested && opts.EngineMode == BenchEngineMode.NativeD3d11Mf)
                engine.RequestStop(false);
            if (parts.All(p => p.HardwareSupported))
                cell.FormatVerified = true;
            var bad = parts.Where(p => !p.Supported).OrderBy(p => p.State == CellRunState.Skipped).FirstOrDefault();
            if (bad != null || !window.Complete || (enc > 0 && window.Encoded <= 0) || (dec > 0 && window.Decoded <= 0))
            {
                issue = $"{title} · {bad?.Note ?? "无有效共同计时窗口"}";
                formatFailure = bad?.FormatMismatch == true ? bad : null;
                failure = bad?.State == CellRunState.Unsupported && (enc + dec == 1 || bad.FormatMismatch)
                    ? CellRunState.Unsupported : CellRunState.Error;
                log?.Invoke(issue);
                return null;
            }

            data.State = CellRunState.Supported;
            data.Supported = true;
            data.FormatVerified = parts.All(p => p.HardwareSupported);
            data.ToolName = string.Join(" / ", parts.Select(p => p.ToolName));
            data.ElapsedSeconds = window.Seconds;
            data.Frames = window.Encoded + window.Decoded;
            double e = window.Encoded / window.Seconds, d = window.Decoded / window.Seconds;
            data.Fps = cell.Combined ? null : Math.Round(e + d, 1);
            data.BitrateMbps = parts.FirstOrDefault(p => p.Direction == CodecDirection.Encode)?.BitrateMbps;
            data.PsnrDb = cell.Combined ? null : parts[0].PsnrDb;
            data.OutputPixelFormat = parts.FirstOrDefault(p => p.Direction == CodecDirection.Encode)?.OutputPixelFormat ?? parts[0].OutputPixelFormat;
            var trial = new Trial(data, enc, dec, e, d, window.Stable);
            log?.Invoke($"  {title} · 编 {e:F1} / 解 {d:F1} FPS · {(trial.Watts is double watts ? $"{watts:F1} W" : "功耗 —")}");
            return trial;
        }

        async Task<BenchCellResult?> Baseline(CodecDirection dir)
        {
            var prior = suite?.FirstOrDefault(c => c.Direction == dir && c.StressTest &&
                c.CodecKey == cell.CodecKey && c.ResolutionName == cell.ResolutionName && c.ComboKey == cell.ComboKey);
            if (prior == null)
            {
                prior = dir == CodecDirection.Encode ? encSpec : decSpec;
                await MeasureFullLoadAsync(engine, prior, opts, source, log, ct, _ =>
                    Update($"{prior.DirectionLabel}基线\n{prior.ProgressText}"), null);
            }
            if (prior.Supported && prior.Fps > 0 && prior.FullLoad != null) return prior;
            failure = prior.State == CellRunState.Unsupported ? CellRunState.Unsupported : CellRunState.Error;
            formatFailure = prior.FormatMismatch ? prior : null;
            Fail($"{prior.DirectionLabel}基线不可用 · {prior.Note}");
            return null;
        }

        BenchCellResult? soloE = null, soloD = null;
        int startE = maxE > 0 ? 1 : 0, startD = maxD > 0 ? 1 : 0;
        if (cell.Combined)
        {
            soloE = await Baseline(CodecDirection.Encode);
            if (soloE == null) return;
            soloD = await Baseline(CodecDirection.Decode);
            if (soloD == null) return;
            startE = soloE.ConcurrentStreams;
            startD = soloD.ConcurrentStreams;
        }

        var attempts = new List<Trial>();
        var initial = await Run(startE, startD, true);
        while (initial == null && cell.Combined && (startE > 1 || startD > 1))
        {
            startE = Math.Max(1, startE / 2);
            startD = Math.Max(1, startD / 2);
            initial = await Run(startE, startD, true);
        }
        if (initial == null) { Fail(issue); return; }
        attempts.Add(initial);
        double Score(Trial t)
        {
            if (!cell.Combined) return t.E + t.D;
            double e = t.E / soloE!.Fps!.Value, d = t.D / soloD!.Fps!.Value;
            return Math.Min(e, d);
        }
        Trial best = initial;
        bool plateauE = maxE == 0, plateauD = maxD == 0;
        bool steadyPower = true;
        async Task<bool> Increase(bool encode)
        {
            int limit = encode ? maxE : maxD;
            var previous = best;
            int n = encode ? previous.Enc : previous.Dec;
            int flat = 0;
            while (n < limit)
            {
                int nextCount = Math.Min(limit, n < 4 ? n + 1 : n + Math.Max(1, n / 2));
                var trial = await Run(encode ? nextCount : previous.Enc, encode ? previous.Dec : nextCount, true);
                while (trial == null && nextCount > n + 1)
                {
                    nextCount = (n + nextCount) / 2;
                    trial = await Run(encode ? nextCount : previous.Enc, encode ? previous.Dec : nextCount, true);
                }
                if (trial == null) return false;
                attempts.Add(trial);
                double gain = encode ? trial.E / previous.E : trial.D / previous.D;
                flat = gain < 1.03 ? flat + 1 : 0;
                if (Score(trial) > Score(best)) best = trial;
                if (flat >= 2)
                {
                    if (trial.Watts is double a && previous.Watts is double b && b > 0 &&
                        trial.Data.PowerSource == previous.Data.PowerSource && Math.Abs(a - b) > b * 0.05)
                        steadyPower = false;
                    return true;
                }
                n = nextCount;
                previous = trial;
            }
            return false;
        }
        if (maxE > 0) plateauE = await Increase(true);
        if (maxD > 0) plateauD = await Increase(false);

        // Prefer a verified, smaller load close to peak throughput. Combined scores
        // use the weaker retention ratio so one fast direction cannot mask the other.
        var ranked = attempts.OrderByDescending(t => Score(t) >= Score(best) * 0.97)
            .ThenByDescending(t => t.Data.EngineUsageVerified && t.Data.EngineUsage >= 95)
            .ThenByDescending(t => Score(t) >= Score(best) * 0.97 ? 0 : Score(t))
            .ThenBy(t => t.Enc + t.Dec).ToList();
        Update("恢复待机 · 测量功耗基线");
        var idle = await IdleAsync(cell.Target, opts, ct);
        Trial? final = null;
        bool retried = false;
        foreach (var candidate in ranked)
        {
            final = await Run(candidate.Enc, candidate.Dec, false);
            if (final != null) break;
            retried = true;
        }
        if (final == null) { Fail(issue); return; }
        var result = final.Data;
        bool saturated = plateauE && plateauD && !retried && Score(final) >= 0.95 * Score(best);
        bool verified = !cell.Target.IsSoftware && saturated && final.Stable && result.EngineUsageVerified && result.EngineUsage >= 95;
        string status = !final.Stable ? "测量未稳定" : verified ? "满载已确认" :
            retried || (issue.Length > 0 && !saturated) ? "资源或会话受限" :
            !plateauE || !plateauD ? "达到测试上限，未确认饱和" :
            !saturated ? "正式吞吐低于探测值" :
            result.EngineUsage is < 95 ? "吞吐饱和，可能存在其他瓶颈" : "吞吐已饱和，独立引擎占用率未确认";
        double? keepE = cell.Combined ? 100 * final.E / soloE!.Fps : null;
        double? keepD = cell.Combined ? 100 * final.D / soloD!.Fps : null;
        result.FullLoad = new(final.Enc, final.Dec, maxE > 0 ? final.E : null, maxD > 0 ? final.D : null,
            keepE, keepD, status, verified);
        string description = cell.Combined
            ? $"{result.FullLoad.Streams} · {result.FullLoad.Rates} FPS · 单项基线 编 {soloE!.Fps:F1} / 解 {soloD!.Fps:F1} FPS · 性能保持率 编 {keepE:F1}% / 解 {keepD:F1}%"
            : $"{result.ConcurrentStreams} 路 · {result.Fps:F1} FPS";
        result.Note = $"{status} · {description} · {result.LoadDescription}";
        if (!steadyPower) result.Note += " · 探测功耗变化超过 5%";
        if (issue.Length > 0) result.Note += $" · {issue}";
        if (opts.EnablePowerSampling && idle.IdleWatts == null) result.Note += $" · {idle.Reason}";
        cell.TakeRound(result);
        cell.PowerIdleW = result.PowerSource == idle.Source ? idle.IdleWatts : null;
        cell.ProgressText = "";
    }
}


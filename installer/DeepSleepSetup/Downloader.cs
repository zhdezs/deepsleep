using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSleepSetup;

/// <summary>下载状态快照，直接喂给界面。</summary>
internal sealed class DownloadProgress
{
    public long Done;
    public long Total;
    /// <summary>瞬时速度（KB/s），滑动平均。</summary>
    public double Kbps;
    /// <summary>当前用的源（Gitee / GitHub / 镜像域名）。</summary>
    public string Source = "";
    public int SourceIndex;
    public int SourceCount;
    public int Attempt;

    public double Percent => Total > 0 ? Math.Min(100.0, Done * 100.0 / Total) : 0;
}

/// <summary>下载失败（所有源都试过）时抛这个，界面拿 Message 直接显示。</summary>
internal sealed class DownloadFailedException : Exception
{
    public DownloadFailedException(string message) : base(message) { }
}

/// <summary>当前源慢到离谱（GitHub 直连在国内常见 30KB/s），主动换下一个源。</summary>
internal sealed class SlowSourceException : Exception
{
    public SlowSourceException(string message) : base(message) { }
}

/// <summary>
/// 多源下载器：按 Gitee → GitHub → 加速镜像的顺序挨个试，支持断点续传、
/// 死链超时判定、SHA256 校验。校验不通过就换下一个源，绝不用坏包安装。
/// </summary>
internal static class Downloader
{
    private const int BufferSize = 128 * 1024;
    private const int StallSeconds = 20;          // 读完一包数据后 20 秒没下文 → 判定卡死
    private const int MaxAttemptsPerSource = 2;
    /// <summary>试了下发现比这还慢（且还有别的源）就换源。GitHub 直连在国内常年 30KB/s。</summary>
    private const double TooSlowKbps = 80;
    private const int SlowCheckAfterSeconds = 15;

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        try
        {
            System.Net.ServicePointManager.SecurityProtocol =
                System.Net.SecurityProtocolType.Tls12 | (System.Net.SecurityProtocolType)12288;
        }
        catch
        {
            try { System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12; } catch { }
        }

        // Timeout 只作用于"拿到响应头"之前；大文件靠下面的 StallSeconds 判卡死，
        // 不能用 HttpClient.Timeout（72MB 慢网络上一定会超时误杀）
        var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        hc.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "deepsleep-setup (+https://github.com/zhdezs/deepsleep)");
        return hc;
    }

    /// <summary>下载器自己的缓存目录（跨次复用：同一个包第二次装就不用再下）。</summary>
    public static string CacheDir =>
        Path.Combine(Path.GetTempPath(), "deepsleep-setup");

    /// <summary>
    /// 下载整包到本地，返回文件路径。
    /// <paramref name="log"/> 用于把「哪个源失败、为什么」写进日志/界面，方便排查。
    /// </summary>
    public static async Task<string> DownloadAsync(ReleaseInfo info, IProgress<DownloadProgress>? progress,
                                                   Action<string>? log, CancellationToken ct)
    {
        if (info.Urls.Count == 0) throw new DownloadFailedException("没有可用的下载地址。");

        Directory.CreateDirectory(CacheDir);
        string final = Path.Combine(CacheDir, info.PackageName.Length > 0 ? info.PackageName : "deepsleep-win-x64.zip");
        string part = final + ".part";

        // 上次已经下完并校验过的，直接用（省 72MB 流量）
        if (File.Exists(final) && (info.Size <= 0 || new FileInfo(final).Length == info.Size))
        {
            if (info.Sha256.Length == 0 || string.Equals(Sha256Of(final), info.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke("复用已下载的安装包：" + final);
                return final;
            }
            TryDelete(final);
        }

        var failures = new List<string>();
        for (int si = 0; si < info.Urls.Count; si++)
        {
            string url = info.Urls[si];
            for (int attempt = 1; attempt <= MaxAttemptsPerSource; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await DownloadOnceAsync(url, part, info, si, attempt, progress, log, ct).ConfigureAwait(false);

                    long got = new FileInfo(part).Length;
                    if (info.Size > 0 && got != info.Size)
                        throw new IOException($"大小不符：应为 {info.Size} 字节，实际 {got} 字节");

                    if (info.Sha256.Length > 0)
                    {
                        string actual = Sha256Of(part);
                        if (!string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new IOException($"SHA256 校验失败（{actual.Substring(0, 12)}… ≠ {info.Sha256.Substring(0, 12)}…）");
                    }
                    else
                    {
                        VerifyZip(part);      // 没有官方摘要时至少确认包是完整能读的 zip
                    }

                    TryDelete(final);
                    File.Move(part, final);
                    log?.Invoke(info.Sha256.Length > 0
                        ? "SHA256 校验通过：" + info.Sha256.Substring(0, 16) + "…"
                        : "包结构校验通过（无官方摘要可比对）");
                    return final;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;                    // 用户点了取消，别再往下试
                }
                catch (SlowSourceException ex)
                {
                    // 慢到没法用（而且是第一个源、后面还有备份）：别白白等 40 分钟，直接换源
                    failures.Add($"{HostOf(url)}：{ex.Message}");
                    log?.Invoke($"源太慢，放弃 {HostOf(url)}：{ex.Message}");
                    break;
                }
                catch (Exception ex)
                {
                    string why = ex is TimeoutException ? ex.Message : ShortError(ex);
                    failures.Add($"{HostOf(url)} 第{attempt}次：{why}");
                    log?.Invoke($"下载失败 {HostOf(url)} #{attempt}：{ex.GetType().Name} {ex.Message}");

                    // 同一个源第 2 次尝试才走续传；校验失败必须删掉重下（断点续传救不了坏数据）
                    bool hashOrSizeProblem = ex is IOException && !(ex is HttpRequestException);
                    if (hashOrSizeProblem) TryDelete(part);
                    await Task.Delay(attempt == 1 ? 400 : 1200, ct).ConfigureAwait(false);
                }
            }
        }

        throw new DownloadFailedException(
            "所有下载源都失败了：" + Environment.NewLine + string.Join(Environment.NewLine, failures.ToArray()));
    }

    private static async Task DownloadOnceAsync(string url, string part, ReleaseInfo info,
                                                int sourceIndex, int attempt,
                                                IProgress<DownloadProgress>? progress,
                                                Action<string>? log, CancellationToken ct)
    {
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > 0 && info.Size > 0 && have > info.Size) { TryDelete(part); have = 0; }

        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
            log?.Invoke(have > 0 ? $"续传 {HostOf(url)} 从 {have} 字节起" : $"开始下载 {HostOf(url)}");

            using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

                bool resumed = resp.StatusCode == System.Net.HttpStatusCode.PartialContent;
                if (!resumed) have = 0;         // 服务器不认 Range，只能从头写

                long total = info.Size;
                if (total <= 0)
                {
                    long? len = resp.Content.Headers.ContentLength;
                    if (len.HasValue) total = len.Value + have;
                }

                var snap = new DownloadProgress
                {
                    Total = total,
                    Done = have,
                    Source = HostOf(url),
                    SourceIndex = sourceIndex + 1,
                    SourceCount = info.Urls.Count,
                    Attempt = attempt,
                };

                using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = new FileStream(part, resumed ? FileMode.Append : FileMode.Create,
                                                FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
                {
                    var buf = new byte[BufferSize];
                    var clock = Stopwatch.StartNew();
                    long lastReport = 0, lastBytes = have, startBytes = have;
                    double kbps = 0;
                    bool slowChecked = false;

                    while (true)
                    {
                        int n = await ReadWithStallAsync(src, buf, ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);

                        snap.Done += n;
                        if (clock.ElapsedMilliseconds - lastReport >= 350)
                        {
                            double secs = (clock.ElapsedMilliseconds - lastReport) / 1000.0;
                            if (secs > 0)
                            {
                                double inst = (snap.Done - lastBytes) / 1024.0 / secs;
                                kbps = kbps <= 0 ? inst : kbps * 0.7 + inst * 0.3;   // 滑动平均，别让数字乱跳
                            }
                            snap.Kbps = kbps;
                            lastReport = clock.ElapsedMilliseconds;
                            lastBytes = snap.Done;
                            progress?.Report(snap);
                        }

                        // 开跑 15 秒后看一眼平均速度：慢得没法用就换源（只在还有别的源时）
                        if (!slowChecked && clock.Elapsed.TotalSeconds >= SlowCheckAfterSeconds)
                        {
                            slowChecked = true;
                            double avg = (snap.Done - startBytes) / 1024.0 / clock.Elapsed.TotalSeconds;
                            if (avg < TooSlowKbps && sourceIndex + 1 < info.Urls.Count)
                                throw new SlowSourceException($"只有 {avg:0} KB/s，不值得等");
                        }
                    }

                    snap.Kbps = 0;
                    progress?.Report(snap);
                }
            }
        }
    }

    /// <summary>读一块数据；<see cref="StallSeconds"/> 秒没有任何字节就判卡死，换源重试。</summary>
    private static async Task<int> ReadWithStallAsync(Stream src, byte[] buf, CancellationToken ct)
    {
        Task<int> read = src.ReadAsync(buf, 0, buf.Length, ct);
        Task delay = Task.Delay(TimeSpan.FromSeconds(StallSeconds), ct);
        Task done = await Task.WhenAny(read, delay).ConfigureAwait(false);
        if (done != read)
            throw new TimeoutException($"{StallSeconds} 秒没收到数据（连接像卡住了）");
        return await read.ConfigureAwait(false);
    }

    /// <summary>没有官方摘要时的兜底：把 zip 中央目录整个读一遍，条目数和解压总量都正常才算完整。</summary>
    internal static void VerifyZip(string path)
    {
        using (var zip = System.IO.Compression.ZipFile.OpenRead(path))
        {
            if (zip.Entries.Count < 50) throw new IOException("安装包条目过少，可能没下完");
            long total = 0;
            foreach (var e in zip.Entries) total += e.Length;
            if (total < 50L * 1024 * 1024) throw new IOException("安装包解压后体积异常，可能没下完");
        }
    }

    internal static string Sha256Of(string path)
    {
        using (var sha = SHA256.Create())
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: false))
        {
            byte[] hash = sha.ComputeHash(fs);
            var sb = new System.Text.StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    internal static string HostOf(string url)
    {
        try { return new Uri(url).Host; } catch { return url; }
    }

    private static string ShortError(Exception ex)
    {
        string m = ex.Message.Replace("\r", " ").Replace("\n", " ");
        return m.Length > 120 ? m.Substring(0, 120) + "…" : m;
    }

    internal static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

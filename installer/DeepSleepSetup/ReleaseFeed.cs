using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSleepSetup;

/// <summary>一次安装要用到的全部信息：装哪个版本、从哪几个地址下、下来后拿什么校验。</summary>
internal sealed class ReleaseInfo
{
    /// <summary>对外版本号（不带 v），例如 3.2.4。</summary>
    public string Version = "";
    /// <summary>发布 tag，例如 v3.2.4（拼下载地址要用）。</summary>
    public string Tag = "";
    /// <summary>整包文件名，例如 deepsleep-3.2.4-win-x64.zip。</summary>
    public string PackageName = "";
    /// <summary>整包字节数；0 = 未知。</summary>
    public long Size;
    /// <summary>整包 SHA256（小写十六进制）；空 = 没拿到，退化成 zip 结构校验。</summary>
    public string Sha256 = "";
    /// <summary>候选下载地址，按优先级排好（Gitee 优先，其次 GitHub，最后加速镜像）。</summary>
    public readonly List<string> Urls = new();
    /// <summary>信息从哪发现的，只用于界面显示（GitHub / Gitee / 内置版本 / 手动指定）。</summary>
    public string DiscoveredFrom = "";

    public bool HasUrls => Urls.Count > 0;
}

/// <summary>
/// 发布源探测：不依赖任何"清单文件必须随仓库提交"的假设，直接问两个代码仓库的 Releases API。
/// GitHub 的资产现在自带 <c>digest: sha256:...</c>，所以哪怕包是从 Gitee 或加速镜像下来的，
/// 也能用官方摘要校验 —— 这是这套方案敢"从仓库现下"的底气。
/// </summary>
internal static class ReleaseFeed
{
    private const string Owner = "zhdezs";
    private const string Repo = "deepsleep";

    /// <summary>官方源：自家服务器上的站点（Cloudflare 前面挡着，单独备案/换机都不用改安装器）。</summary>
    internal const string OfficialBase = "https://deepsleep.liziserver.site";
    /// <summary>发布清单：比 Releases API 简单得多，一个 JSON 就够。</summary>
    internal const string OfficialManifest = OfficialBase + "/dl/latest.json";

    /// <summary>国内优先用的镜像前缀（与主程序 Updater.Mirrors 保持一致）。</summary>
    internal static readonly string[] Mirrors =
    {
        "https://ghproxy.net/",
        "https://gh-proxy.com/",
        "https://hub.gitmirror.com/",
    };

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        try
        {
            // net48 默认还可能是 TLS1.0/1.1，GitHub / Gitee 都会直接断
            ServicePointManager.SecurityProtocol =
                SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; // 12288 = Tls13
        }
        catch
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch { }
        }

        var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        hc.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "deepsleep-setup (+https://github.com/zhdezs/deepsleep)");
        hc.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json, application/json");
        return hc;
    }

    /// <summary>编译期打进来的版本号（src\Directory.Build.props）：所有 API 都不通时拿它兜底。</summary>
    internal static string BuiltVersion
    {
        get
        {
            try
            {
                foreach (var a in typeof(ReleaseFeed).Assembly.GetCustomAttributes(typeof(AssemblyMetadataAttribute), false))
                    if (a is AssemblyMetadataAttribute m && m.Key == "DeepSleepVersion" && !string.IsNullOrWhiteSpace(m.Value))
                        return m.Value!.Trim().TrimStart('v', 'V');
            }
            catch { }
            var v = typeof(ReleaseFeed).Assembly.GetName().Version;
            return v == null ? "" : v.ToString(3);
        }
    }

    /// <summary>
    /// 找出要装的包。<paramref name="forcedUrl"/> 非空时跳过所有探测（离线/内网/调试用）。
    /// 返回 null 表示彻底没辙（一个源都问不到，内置版本也拼不出地址）。
    /// </summary>
    public static async Task<ReleaseInfo?> ResolveAsync(string? forcedUrl, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(forcedUrl))
        {
            var forced = new ReleaseInfo
            {
                Version = BuiltVersion,
                Tag = "v" + BuiltVersion,
                PackageName = "deepsleep-" + BuiltVersion + "-win-x64.zip",
                DiscoveredFrom = "手动指定",
            };
            forced.Urls.Add(forcedUrl!.Trim());
            return forced;
        }

        ReleaseInfo? of = null, gh = null, gt = null;

        // 三路并发问：官方清单、GitHub、Gitee。官方优先，仓库只用来兜底/补 SHA256。
        Task<ReleaseInfo?> ofTask = TryOfficialAsync(ct);
        Task<ReleaseInfo?> ghTask = TryGitHubAsync(ct);
        Task<ReleaseInfo?> gtTask = TryGiteeAsync(ct);
        try { await Task.WhenAll(ofTask, ghTask, gtTask).ConfigureAwait(false); } catch { }
        of = DoneOf(ofTask);
        gh = DoneOf(ghTask);
        gt = DoneOf(gtTask);

        ReleaseInfo? best = Newest(of, gh, gt);
        if (best == null)
        {
            // 三个源都哑了：用编译期版本直接拼地址，release 存在就还能装
            string v = BuiltVersion;
            if (string.IsNullOrWhiteSpace(v)) return null;
            best = new ReleaseInfo
            {
                Version = v,
                Tag = "v" + v,
                PackageName = "deepsleep-" + v + "-win-x64.zip",
                DiscoveredFrom = "内置版本",
            };
        }
        else
        {
            // 同一版本号时互补：谁有 size / sha256 就补进来（GitHub 自带 digest，最容易拿到）
            foreach (var other in new[] { of, gh, gt })
            {
                if (other == null || !SameVersion(other.Version, best.Version)) continue;
                if (best.Size <= 0 && other.Size > 0) best.Size = other.Size;
                if (best.Sha256.Length == 0 && other.Sha256.Length > 0) best.Sha256 = other.Sha256;
                if (!best.PackageName.Contains("-win-x64")) best.PackageName = other.PackageName;
            }
        }

        AddUrls(best, of != null && SameVersion(of.Version, best.Version) ? of.Urls : null);
        return best.HasUrls ? best : null;
    }

    /// <summary>任务成功跑完才取结果，异常/取消一律当"这个源没问到"。</summary>
    private static ReleaseInfo? DoneOf(Task<ReleaseInfo?> t)
    {
        try { return t.Status == TaskStatus.RanToCompletion ? t.Result : null; } catch { return null; }
    }

    /// <summary>版本号挑最新的；同版本按 官方 &gt; GitHub &gt; Gitee 的顺序取（官方清单是发布时写的，最可靠）。</summary>
    private static ReleaseInfo? Newest(params ReleaseInfo?[] feeds)
    {
        ReleaseInfo? best = null;
        foreach (var f in feeds)
        {
            if (f == null || f.Version.Length == 0) continue;
            if (best == null) { best = f; continue; }
            int cmp = CompareVersion(f.Version, best.Version);
            if (cmp > 0) best = f;          // 严格更新才换，同版本保留前面的（官方在第一位）
        }
        return best;
    }

    private static bool SameVersion(string a, string b) => CompareVersion(a, b) == 0;

    private static int CompareVersion(string a, string b)
    {
        if (Version.TryParse((a ?? "").Trim().TrimStart('v', 'V'), out var va) &&
            Version.TryParse((b ?? "").Trim().TrimStart('v', 'V'), out var vb))
            return va.CompareTo(vb);
        return string.CompareOrdinal(a ?? "", b ?? "");
    }

    /// <summary>
    /// 排候选地址：**官方源永远第一**（自家服务器 + Cloudflare，国内直连最快、可续传、可统计），
    /// 然后是 Gitee（国内直连几十 MB/s），再次 GitHub 原始地址，最后才是加速镜像。
    ///
    /// 别把 GitHub 的 browser_download_url 放前面：国内用户会卡在 30KB/s（实测 6 分钟才 10MB）。
    /// </summary>
    private static void AddUrls(ReleaseInfo info, IReadOnlyList<string>? officialUrls)
    {
        if (info.PackageName.Length == 0) return;

        var official = new List<string>();
        if (officialUrls != null)
            foreach (var u in officialUrls)
                if (!string.IsNullOrWhiteSpace(u) && !official.Contains(u)) official.Add(u);
        // 清单里没给 urls 时，按包名自己拼一个
        if (official.Count == 0 && info.Version.Length > 0)
            official.Add($"{OfficialBase}/dl/{info.PackageName}");

        string tag = info.Tag.Length > 0 ? info.Tag : "v" + info.Version;
        string ghUrl = $"https://github.com/{Owner}/{Repo}/releases/download/{tag}/{info.PackageName}";
        string gtUrl = $"https://gitee.com/{Owner}/{Repo}/releases/download/{tag}/{info.PackageName}";

        var gitee = new List<string>();
        var github = new List<string>();
        foreach (var u in info.Urls)
        {
            if (u.StartsWith(OfficialBase, StringComparison.OrdinalIgnoreCase)) official.Add(u);
            else if (u.IndexOf("gitee.com", StringComparison.OrdinalIgnoreCase) >= 0) gitee.Add(u);
            else github.Add(u);
        }
        if (!gitee.Contains(gtUrl)) gitee.Add(gtUrl);
        if (!github.Contains(ghUrl)) github.Add(ghUrl);

        var ordered = new List<string>();
        foreach (var u in official) if (!ordered.Contains(u)) ordered.Add(u);
        foreach (var u in gitee) if (!ordered.Contains(u)) ordered.Add(u);
        foreach (var u in github) if (!ordered.Contains(u)) ordered.Add(u);
        foreach (var m in Mirrors)
        {
            string u = m + ghUrl;
            if (!ordered.Contains(u)) ordered.Add(u);
        }

        info.Urls.Clear();
        info.Urls.AddRange(ordered);
    }

    /// <summary>net48 的 HttpClient 没有带 CancellationToken 的 GetStringAsync 重载，这里补一个。</summary>
    private static async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
    }

    // ---- 三个发布源 ----

    /// <summary>
    /// 官方清单：<c>https://deepsleep.liziserver.site/dl/latest.json</c>
    /// <code>
    /// { "version":"3.2.4", "tag":"v3.2.4", "package":"deepsleep-3.2.4-win-x64.zip",
    ///   "size":75581707, "sha256":"…", "urls":["/dl/deepsleep-3.2.4-win-x64.zip"] }
    /// </code>
    /// urls 可省略（缺省按 /dl/包名 拼）；相对路径也认，会补成 OfficialBase 开头。
    /// 清单读不到就返回 null，不抛错 —— 仓库那边还能兜。
    /// </summary>
    private static async Task<ReleaseInfo?> TryOfficialAsync(CancellationToken ct)
    {
        try
        {
            string body = await GetStringAsync(OfficialManifest, ct).ConfigureAwait(false);
            var root = Json.ParseObject(body);
            if (root == null) return null;

            string version = (Json.Str(root, "version") ?? "").Trim().TrimStart('v', 'V');
            string package = (Json.Str(root, "package") ?? "").Trim();
            if (package.Length == 0 && version.Length > 0)
                package = $"deepsleep-{version}-win-x64.zip";
            if (package.Length == 0) return null;

            var info = new ReleaseInfo
            {
                Version = version,
                Tag = (Json.Str(root, "tag") ?? (version.Length > 0 ? "v" + version : "")).Trim(),
                PackageName = package,
                Size = Json.Num(root, "size"),
                Sha256 = (Json.Str(root, "sha256") ?? "").Trim().ToLowerInvariant(),
                DiscoveredFrom = "官方源",
            };

            foreach (var item in Json.Arr(root, "urls") ?? new List<object>())
            {
                if (!(item is string s) || s.Trim().Length == 0) continue;
                s = s.Trim();
                string full = s.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? s
                    : OfficialBase + (s.StartsWith("/") ? s : "/" + s);
                if (!info.Urls.Contains(full)) info.Urls.Add(full);
            }
            return info;
        }
        catch { return null; }
    }

    private static async Task<ReleaseInfo?> TryGitHubAsync(CancellationToken ct)
    {
        try
        {
            string url = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";
            string body = await GetStringAsync(url, ct).ConfigureAwait(false);
            var root = Json.ParseObject(body);
            if (root == null) return null;

            string tag = Json.Str(root, "tag_name") ?? "";
            if (tag.Length == 0) return null;

            var info = new ReleaseInfo
            {
                Tag = tag,
                Version = tag.TrimStart('v', 'V'),
                DiscoveredFrom = "GitHub",
            };

            foreach (var item in Json.Arr(root, "assets") ?? new List<object>())
            {
                if (!(item is Dictionary<string, object> asset)) continue;
                string name = Json.Str(asset, "name") ?? "";
                if (!IsWindowsPackage(name)) continue;

                info.PackageName = name;
                info.Size = Json.Num(asset, "size");
                string digest = Json.Str(asset, "digest") ?? "";
                if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    info.Sha256 = digest.Substring(7).Trim().ToLowerInvariant();
                string dl = Json.Str(asset, "browser_download_url") ?? "";
                if (dl.Length > 0) info.Urls.Add(dl);
                break;
            }

            if (info.PackageName.Length == 0)
                info.PackageName = $"deepsleep-{info.Version}-win-x64.zip";
            return info;
        }
        catch { return null; }
    }

    private static async Task<ReleaseInfo?> TryGiteeAsync(CancellationToken ct)
    {
        try
        {
            string url = $"https://gitee.com/api/v5/repos/{Owner}/{Repo}/releases/latest";
            string body = await GetStringAsync(url, ct).ConfigureAwait(false);
            var root = Json.ParseObject(body);
            if (root == null) return null;

            string tag = Json.Str(root, "tag_name") ?? Json.Str(root, "name") ?? "";
            if (tag.Length == 0) return null;
            if (!tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) && tag.IndexOf(' ') >= 0)
                tag = "";                       // "deepsleep 3.2.4" 这种不是 tag，宁可不要
            if (tag.Length == 0) return null;

            var info = new ReleaseInfo
            {
                Tag = tag,
                Version = tag.TrimStart('v', 'V'),
                DiscoveredFrom = "Gitee",
            };

            foreach (var item in Json.Arr(root, "assets") ?? new List<object>())
            {
                if (!(item is Dictionary<string, object> asset)) continue;
                string name = Json.Str(asset, "name") ?? "";
                if (!IsWindowsPackage(name)) continue;

                info.PackageName = name;
                info.Size = Json.Num(asset, "size");
                // Gitee API 的 size 恒为 0 也不影响：下载完按 Content-Length 校验收到的字节数
                string dl = Json.Str(asset, "browser_download_url") ?? "";
                if (dl.Length > 0) info.Urls.Add(dl);
                break;
            }

            if (info.PackageName.Length == 0)
                info.PackageName = $"deepsleep-{info.Version}-win-x64.zip";
            return info;
        }
        catch { return null; }
    }

    /// <summary>
    /// 挑"Windows 桌面版整包"。必须排掉 <c>deepsleep-core-*-win-x64.zip</c>（内核版，没有界面）。
    /// </summary>
    internal static bool IsWindowsPackage(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (!name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.IndexOf("core-", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        return name.StartsWith("deepsleep-", StringComparison.OrdinalIgnoreCase);
    }
}

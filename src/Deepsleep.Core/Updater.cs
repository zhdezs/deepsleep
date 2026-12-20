using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>OTA 更新清单。</summary>
public sealed class UpdateInfo
{
public string Version { get; set; } = "";
/// <summary>内部构建号（版本号第 4 段）。版本号相同时靠它判断谁更新；0 = 对方没写，按老规矩当没有新版。</summary>
public int Build { get; set; }
/// <summary>对方这次构建的内部代号（发布说明里的 build 行 / 清单里的 code 字段）。</summary>
public string Code { get; set; } = "";
public string Url { get; set; } = "";
/// <summary>国内加速地址（Gitee 同名仓库的同一版本）；有就优先用它下载。</summary>
public string MirrorUrl { get; set; } = "";
/// <summary>Gitee 上把安装包切成了多片（单附件 100MB 上限）；有值就逐片下载再拼回整包。</summary>
public List<string> PartUrls { get; set; } = new();
/// <summary>每片的字节数，顺序与 PartUrls 一致（用于进度显示与完整性判断）。</summary>
public List<long> PartSizes { get; set; } = new();
public string Sha256 { get; set; } = "";
/// <summary>资产大小（字节），用于判断下载是否完整。</summary>
public long Size { get; set; }
public string Notes { get; set; } = "";
/// <summary>这个更新信息是从哪个源读到的：github / gitee / manifest。</summary>
public string Source { get; set; } = "";
/// <summary>更新源只填了 Gitee、没有 GitHub 可回退（显式填 Gitee 仓库时）。</summary>
public bool GiteeOnly { get; set; }
/// <summary>从 Gitee 整包地址回退 GitHub 时用的直链候选（已含加速镜像）。</summary>
public List<string> FallbackUrls { get; set; } = new();
}

/// <summary>OTA 自动更新：检查清单 → 下载安装包（SHA256 校验）→ 退出后静默覆盖安装 → 自动重启。</summary>
public static class Updater
{
public static string CurrentVersion { get; } = ReadCurrentVersion();

/// <summary>预览版提示语：非空时界面顶部常驻显示。正式版留空即可。</summary>
public const string PreviewNotice = "预览版本，不保证稳定性";

/// <summary>官网下载目录：清单里的 android 段只写文件名时，拼这个前缀取完整包。</summary>
private const string OfficialDownloadBase = "https://deepsleep.liziserver.site/dl/";

/// <summary>当前内部构建号（版本号第 4 段，见 src\Directory.Build.props 里的 &lt;FileVersion&gt;）。</summary>
public static int CurrentBuild { get; } = ReadCurrentBuild();

/// <summary>当前构建的内部代号（Directory.Build.props 的 &lt;DeepSleepCode&gt;，编译进程序集元数据）。</summary>
public static string CurrentCode { get; } = AsmMeta("DeepSleepCode");

/// <summary>界面上显示的完整版本：3.2.3 · nebula.4（没有代号/构建号时自动退化）。</summary>
public static string CurrentDisplay =>
    CurrentCode.Length > 0
        ? (CurrentBuild > 0 ? $"{CurrentVersion} · {CurrentCode}.{CurrentBuild}" : $"{CurrentVersion} · {CurrentCode}")
        : (CurrentBuild > 0 ? $"{CurrentVersion} · b{CurrentBuild}" : CurrentVersion);

/// <summary>GitHub 令牌（私有仓库 / 提高 API 限额）。</summary>
public static string Token { get; private set; } = "";

/// <summary>加密令牌文件的固定位置（安装目录 data 下）。</summary>
public static string TokenPath => Path.Combine(AppContext.BaseDirectory, "data", "github.token");

public static bool HasToken => !string.IsNullOrWhiteSpace(Token);

/// <summary>读取令牌（环境变量优先，其次 DPAPI 文件）。读取失败一律当没配，不抛异常。</summary>
public static string LoadToken()
{
    try
    {
        string env = Environment.GetEnvironmentVariable("DEEPSLEEP_GITHUB_TOKEN") ?? "";
        if (!string.IsNullOrWhiteSpace(env)) { Token = env.Trim(); return Token; }
    }
    catch { /* 环境变量读不到就继续看文件 */ }

    Token = "";
    try
    {
        Token = TokenVault.Load(TokenPath).Trim();   // 多层加密（DPAPI + AES-GCM + 机器绑定 + ACL）
    }
    catch { Token = ""; }
    return Token;
}

/// <summary>HTTP 客户端带上令牌（有才带），GitHub API 强制要求 User-Agent。</summary>
private static void ApplyAuth(HttpClient hc)
{
    if (string.IsNullOrWhiteSpace(Token)) LoadToken();
    if (!string.IsNullOrWhiteSpace(Token))
        hc.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
}

// DPAPI（crypt32.dll）：不引用额外的 NuGet 包，直接用系统 API。
#if WINDOWS
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
private struct DataBlob
{
    public int cbData;
    public IntPtr pbData;
}

[System.Runtime.InteropServices.DllImport("crypt32.dll", SetLastError = true)]
private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr,
    ref DataBlob pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags,
    ref DataBlob pDataOut);

[System.Runtime.InteropServices.DllImport("kernel32.dll")]
private static extern IntPtr LocalFree(IntPtr hMem);

/// <summary>用 DPAPI（当前用户）解密；失败返回空串。</summary>
private static string DpapiUnprotect(byte[] blob)
{
    if (blob.Length == 0) return "";
    var inBlob = new DataBlob
    {
        cbData = blob.Length,
        pbData = System.Runtime.InteropServices.Marshal.AllocHGlobal(blob.Length),
    };
    var outBlob = new DataBlob();
    var entropy = new DataBlob();
    try
    {
        System.Runtime.InteropServices.Marshal.Copy(blob, 0, inBlob.pbData, blob.Length);
        if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 0, ref outBlob))
            return "";
        if (outBlob.cbData <= 0 || outBlob.pbData == IntPtr.Zero) return "";
        byte[] data = new byte[outBlob.cbData];
        System.Runtime.InteropServices.Marshal.Copy(outBlob.pbData, data, 0, outBlob.cbData);
        return Encoding.UTF8.GetString(data);
    }
    catch { return ""; }
    finally
    {
        if (inBlob.pbData != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(inBlob.pbData);
        if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
    }
}
#else
/// <summary>非 Windows 平台没有 DPAPI，一律返回空串。</summary>
private static string DpapiUnprotect(byte[] blob) => "";
#endif

/// <summary>当前版本号：以安装目录里 deepsleep.exe 的文件版本为准，程序集版本只当兜底。</summary>
private static string ReadCurrentVersion()
{
    try
    {
        foreach (var name in new[] { "deepsleep.exe", "deepsleep-core.exe", "deepsleep-core", "deepsleep" })
        {
            string exe = Path.Combine(AppContext.BaseDirectory, name);
            if (!File.Exists(exe)) continue;
            var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
            string fromExe = VersionOnly(CleanVersion(vi.FileVersion ?? vi.ProductVersion));
            if (fromExe.Length > 0) return fromExe;
        }
    }
    catch { }

    try
    {
        var asm = typeof(Updater).Assembly;
        var attr = (System.Reflection.AssemblyInformationalVersionAttribute?)
            Attribute.GetCustomAttribute(asm, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
        string v = VersionOnly(CleanVersion(attr?.InformationalVersion ?? asm.GetName().Version?.ToString()));
        return v.Length > 0 ? v : "1.0.0";
    }
    catch { return "1.0.0"; }
}

/// <summary>当前内部构建号：先读安装目录 exe 的文件版本第 4 段（与 CurrentVersion 同源，升级完不会对不上号）， 读不到再退回程序集元数据里的 DeepSleepBuild。</summary>
private static int ReadCurrentBuild()
{
    try
    {
        foreach (var name in new[] { "deepsleep.exe", "deepsleep-core.exe", "deepsleep-core", "deepsleep" })
        {
            string exe = Path.Combine(AppContext.BaseDirectory, name);
            if (!File.Exists(exe)) continue;
            var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
            int b = BuildOf(vi.FileVersion ?? vi.ProductVersion);
            if (b > 0) return b;
        }
    }
    catch { }
    return BuildOf(AsmMeta("DeepSleepBuild"));
}

/// <summary>读程序集元数据（Directory.Build.props 里的 AssemblyMetadata 项）；没有就返回空串。</summary>
private static string AsmMeta(string key)
{
    try
    {
        foreach (var a in typeof(Updater).Assembly.GetCustomAttributes(
                     typeof(System.Reflection.AssemblyMetadataAttribute), false))
            if (a is System.Reflection.AssemblyMetadataAttribute m &&
                string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase))
                return (m.Value ?? "").Trim();
    }
    catch { }
    return "";
}

/// <summary>取内部构建号：3.2.3.4 取第 4 段；只有一段数字（build: 4）就取它本身；</summary>
private static int BuildOf(string? v)
{
    if (string.IsNullOrWhiteSpace(v)) return 0;
    string s = v.Trim().TrimStart('v', 'V');
    int cut = s.IndexOfAny(new[] { '+', '-', '（', '(', ' ' });
    if (cut > 0) s = s[..cut];
    var parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0) return 0;
    string last = parts.Length >= 4 ? parts[3] : (parts.Length == 1 ? parts[0] : "0");
    string digits = new string(last.TakeWhile(char.IsDigit).ToArray());
    return int.TryParse(digits, out int n) && n > 0 ? n : 0;
}

/// <summary>版本号只留 3 段：第 4 段是内部构建号，交给 CurrentBuild 单独管。</summary>
private static string VersionOnly(string v)
{
    if (string.IsNullOrEmpty(v)) return v;
    var parts = v.Split('.');
    return parts.Length > 3 ? string.Join(".", parts.Take(3)) : v;
}

/// <summary>去掉 +构建元数据、-预览后缀，以及尾部多余的 .0（2.1.0.0 → 2.1.0）。</summary>
private static string CleanVersion(string? v)
{
    if (string.IsNullOrWhiteSpace(v)) return "";
    v = v.Trim();
    int cut = v.IndexOfAny(new[] { '+', '-' });
    if (cut > 0) v = v[..cut];
    var parts = new List<string>(v.Split('.'));
    while (parts.Count > 3 && parts[^1] == "0") parts.RemoveAt(parts.Count - 1);
    return string.Join(".", parts).Trim();
}

/// <summary>统一的 HTTP 客户端：GitHub API 强制要求 User-Agent。</summary>
internal static HttpClient NewClient(TimeSpan timeout)
{
    var hc = new HttpClient { Timeout = timeout };
    hc.DefaultRequestHeaders.UserAgent.ParseAdd("deepsleep-updater/1.0");
    hc.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    hc.DefaultRequestHeaders.CacheControl =
        new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
    ApplyAuth(hc);   // 有令牌就带上：私有仓库 + 提高 API 限额
    return hc;
}

/// <summary>识别 "owner/repo"形式的 GitHub 仓库地址。普通网址、本地路径都会返回 false， 所以可以和 update.json 直链混用，不影响老配置。</summary>
public static bool TryParseGitHub(string text, out string owner, out string repo)
{
    owner = ""; repo = "";
    if (string.IsNullOrWhiteSpace(text)) return false;
    string t = text.Trim();

    if (t.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
    {
        t = t["git@github.com:".Length..];
    }
    else if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
    {
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri)) return false;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)) return false;
        t = uri.AbsolutePath.Trim('/');
    }
    else if (t.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase))
    {
        t = t["github.com/".Length..];
    }

    var parts = t.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length < 2) return false;
    owner = parts[0];
    repo = parts[1];
    if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
    if (owner.Contains(':') || repo.Contains(':') || owner.Contains(' ') || repo.Contains(' ')) return false;
    return owner.Length > 0 && repo.Length > 0;
}

/// <summary>读取更新源，返回比当前版本更新的信息；无更新或失败返回 null。</summary>
/// <param name="giteeFirst">Gitee 优先线路（ 设置里的「更新线路」，默认 Gitee）：GitHub 更新源也会同时看同名 Gitee 仓库并从 Gitee 下载。</param>
public static async Task<UpdateInfo?> CheckAsync(string manifestUrl, bool giteeFirst = true,
                                                 CancellationToken ct = default)
{
    if (string.IsNullOrWhiteSpace(manifestUrl)) return null;
    manifestUrl = manifestUrl.Trim();

    // 1) 显式写 Gitee 仓库 → Gitee Releases API
    if (TryParseGitee(manifestUrl, out string gOwner, out string gRepo))
    {
        var only = await CheckGiteeAsync(gOwner, gRepo, ct).ConfigureAwait(false);
        if (only != null) only.GiteeOnly = true;   // 更新源就是 Gitee：没有 GitHub 可回退
        return IsUpgrade(only) ? only : null;
    }

    // 2) GitHub 仓库 → Releases API（顺便看 Gitee 同名仓库，能加速就加速）
    if (TryParseGitHub(manifestUrl, out string owner, out string repo))
    {
        // 「明明是 Gitee 却慢」的元凶：GitHub 的 api.github.com 是境外地址，国内要么连接被重置、要么一直挂到 20 秒超时，
        // 而它是串行挡在 Gitee 前面的。
        var ghTask = CheckGitHubAsync(owner, repo, ct);
        UpdateInfo? gt = null;
        if (giteeFirst)
        {
            gt = await CheckGiteeAsync(owner, repo, ct).ConfigureAwait(false);
            if (IsUpgrade(gt) && !string.IsNullOrWhiteSpace(gt!.Sha256))
            {
                // 快路径：整条链不依赖 GitHub API。但手上只有 Gitee 地址，
                // 顺手拼一份 GitHub 直链（含镜像）当退路，Gitee 下不动时不至于"无源可试"。
                gt.FallbackUrls = GitHubDirectCandidates(owner, repo, gt);
                return gt;
            }
        }
        var gh = await ghTask.ConfigureAwait(false);

        bool ghNewer = IsUpgrade(gh);
        bool gtNewer = IsUpgrade(gt);

        if (ghNewer && gh != null)
        {
            // 同一个版本 → 只有 Gitee 线路才借 Gitee 的地址下载（整包或分片），SHA256 仍用 GitHub 官方 digest。
            if (giteeFirst)
            {
                // 版本号相同还不够，构建号也得对得上 —— 否则会把 Gitee 上「同版本号的旧构建」
                // 当成 GitHub 新构建的下载地址，装完还是老包（表现为「更新了但没变化」）。
                bool sameVersion = gt != null && SameVersion(gt.Version, gh.Version) &&
                                   (gt.Build == 0 || gh.Build == 0 || gt.Build == gh.Build);
                bool sizeOk = gt != null && (gt.Size == 0 || gh.Size == 0 || gt.Size == gh.Size);
                if (sameVersion && sizeOk)
                {
                    if (gt!.PartUrls.Count > 0)
                    {
                        gh.PartUrls = gt.PartUrls;
                        gh.PartSizes = gt.PartSizes;
                    }
                    else
                    {
                        gh.MirrorUrl = gt.Url;
                    }
                }
            }
            return gh;
        }
        // GitHub 上还没有新版本、Gitee 上有（或 GitHub 挂了）→ 只有 Gitee 线路才用 Gitee 的；
        // GitHub 线路宁可报"检查失败"，也不能背着用户从 Gitee 下。
        if (gtNewer && giteeFirst) return gt;
        if (gh != null || gt != null) return null;   // 两边都读到了，但都不是新版

        // 3) 没有 Release 资产 → 退回仓库里的 update.json
        foreach (string branch in new[] { "main", "master" })
        {
            string raw = $"https://raw.githubusercontent.com/{owner}/{repo}/{branch}/update.json";
            var info = await CheckManifestAsync(raw, ct).ConfigureAwait(false);
            if (info != null) return info;
        }
        return null;
    }

    // 4) 清单直链 / 本地路径
    return await CheckManifestAsync(manifestUrl, ct).ConfigureAwait(false);
}

/// <summary>识别 Gitee 仓库地址。</summary>
public static bool TryParseGitee(string text, out string owner, out string repo)
{
    owner = ""; repo = "";
    if (string.IsNullOrWhiteSpace(text)) return false;
    string t = text.Trim();

    if (t.StartsWith("gitee:", StringComparison.OrdinalIgnoreCase))
    {
        t = t["gitee:".Length..];
    }
    else if (t.StartsWith("git@gitee.com:", StringComparison.OrdinalIgnoreCase))
    {
        t = t["git@gitee.com:".Length..];
    }
    else if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
    {
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri)) return false;
        if (!uri.Host.Equals("gitee.com", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.Equals("www.gitee.com", StringComparison.OrdinalIgnoreCase)) return false;
        t = uri.AbsolutePath.Trim('/');
    }
    else if (t.StartsWith("gitee.com/", StringComparison.OrdinalIgnoreCase))
    {
        t = t["gitee.com/".Length..];
    }
    else return false;

    var parts = t.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length < 2) return false;
    owner = parts[0];
    repo = parts[1];
    if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
    if (owner.Contains(':') || repo.Contains(':') || owner.Contains(' ') || repo.Contains(' ')) return false;
    return owner.Length > 0 && repo.Length > 0;
}

/// <summary>识别分片附件名：xxx.part1 / xxx.part01（片号从 1 开始）。</summary>
public static bool TryParsePartIndex(string name, out int index)
{
    index = 0;
    if (string.IsNullOrWhiteSpace(name)) return false;
    int dot = name.LastIndexOf(".part", StringComparison.OrdinalIgnoreCase);
    if (dot < 0) return false;
    string tail = name[(dot + 5)..].Trim();
    if (tail.Length == 0 || tail.Length > 4) return false;
    foreach (char c in tail) if (!char.IsDigit(c)) return false;
    return int.TryParse(tail, out index) && index > 0;
}

/// <summary>Gitee Releases：api/v5 的 latest，取 tag 当版本、body 当说明、exe 附件当安装包（没有整包就用分片）。</summary>
private static async Task<UpdateInfo?> CheckGiteeAsync(string owner, string repo, CancellationToken ct)
{
    try
    {
        using var hc = NewClient(TimeSpan.FromSeconds(20));
        hc.DefaultRequestHeaders.Accept.Clear();
        hc.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        string api = $"https://gitee.com/api/v5/repos/{owner}/{repo}/releases/latest";
        using var resp = await hc.GetAsync(api, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        string tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        string notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
        string url = "";
        long size = 0;
        var partUrls = new List<string>();
        var partSizes = new List<long>();

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            JsonElement best = default;
            int bestScore = -1;
            var parts = new SortedDictionary<int, (string Url, long Size)>();
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string assetUrl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(assetUrl)) continue;
                long assetSize = a.TryGetProperty("size", out var sz0) && sz0.TryGetInt64(out long sz0v) ? sz0v : 0;

                // 分片（deepsleep-Setup.exe.part1/.part2…）：Gitee 单附件放不下整包时只能切开存
                if (TryParsePartIndex(name, out int partIndex))
                {
                    parts[partIndex] = (assetUrl, assetSize);
                    continue;
                }
                if (!IsInstallerAsset(name)) continue;
                int score = PlatformScore(name);
                if (score > bestScore) { bestScore = score; best = a; }
            }
            if (bestScore >= 0)
            {
                url = best.TryGetProperty("browser_download_url", out var u2) ? u2.GetString() ?? "" : "";
                if (best.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long szv)) size = szv;
            }
            // 没有整包 → 用分片（必须从 1 号片开始、一片不缺；缺片就当这个源没有可用的包）
            if (string.IsNullOrWhiteSpace(url) && parts.Count > 0)
            {
                bool complete = true;
                for (int i = 1; i <= parts.Count; i++)
                    if (!parts.TryGetValue(i, out var pi) || string.IsNullOrWhiteSpace(pi.Url)) { complete = false; break; }
                if (complete)
                {
                    long sum = 0;
                    for (int i = 1; i <= parts.Count; i++)
                    {
                        partUrls.Add(parts[i].Url);
                        partSizes.Add(parts[i].Size);
                        sum += parts[i].Size;
                    }
                    url = partUrls[0];
                    size = sum;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(url)) return null;

        // Gitee 那边没有 size/digest 字段，所以发布脚本会把每个资产的 SHA256 写进 Release 说明
        var shaMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                     notes ?? "", @"(?im)^\s*SHA-?256\s*\(\s*([^)]+?)\s*\)\s*[:：]\s*([0-9a-f]{64})\s*$"))
            shaMap[m.Groups[1].Value.Trim()] = m.Groups[2].Value.ToLowerInvariant();
        string legacySha = "";
        var legacyMatch = System.Text.RegularExpressions.Regex.Match(
            notes ?? "", @"(?i)sha256\s*[:：]\s*([0-9a-f]{64})");
        if (legacyMatch.Success) legacySha = legacyMatch.Groups[1].Value.ToLowerInvariant();

        // 按选中的那个资产名取摘要；分片（deepsleep-Setup.exe.part1）对应整包名
        string sha = "";
        string chosenName = AssetNameFromUrl(url);
        if (chosenName.Length > 0 && shaMap.TryGetValue(chosenName, out string? direct)) sha = direct;
        if (sha.Length == 0 && partUrls.Count > 0 && chosenName.Length > 0)
        {
            string baseName = System.Text.RegularExpressions.Regex.Replace(
                chosenName, @"\.part\d+$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (baseName.Length > 0 && shaMap.TryGetValue(baseName, out string? parted)) sha = parted;
        }
        if (sha.Length == 0) sha = legacySha;
        // 校验行不往界面上显示，更新说明只留人话
        notes = System.Text.RegularExpressions.Regex
            .Replace(notes ?? "", @"(?im)^\s*SHA-?256\s*(\([^)]*\))?\s*[:：].*$", "").Trim();

        return WithBuildMarker(new UpdateInfo
        {
            Version = NormalizeVersion(tag), Url = url, Notes = notes ?? "", Size = size, Source = "gitee",
            Sha256 = sha, PartUrls = partUrls, PartSizes = partSizes,
        });
    }
    catch { return null; }
}

/// <summary>GitHub Releases：取最新 tag 当版本、body 当更新说明、exe 资产当安装包。</summary>
private static async Task<UpdateInfo?> CheckGitHubAsync(string owner, string repo, CancellationToken ct)
{
    try
    {
        using var hc = NewClient(TimeSpan.FromSeconds(20));
        string api = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";
        using var resp = await hc.GetAsync(api, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(
            await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        string notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
        string url = "", sha = "";
        long size = 0;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            JsonElement best = default;
            int bestScore = -1;
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (!IsInstallerAsset(name)) continue;
                int score = PlatformScore(name);
                if (score > bestScore) { bestScore = score; best = a; }
            }
            if (bestScore >= 0)
            {
                string browserUrl = best.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
// 私有仓库用 API 资产地址 + 令牌才能下载；公开仓库继续用浏览器直链
string apiAssetUrl = best.TryGetProperty("url", out var au) ? au.GetString() ?? "" : "";
url = (HasToken && !string.IsNullOrWhiteSpace(apiAssetUrl)) ? apiAssetUrl : browserUrl;
                    if (best.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long szv)) size = szv;
                if (best.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String)
                {
                    string d = dg.GetString() ?? "";
                    int colon = d.IndexOf(':');
                    sha = (colon >= 0 ? d[(colon + 1)..] : d).Trim();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(url)) return null;
        return WithBuildMarker(new UpdateInfo { Version = NormalizeVersion(tag), Url = url, Sha256 = sha, Notes = notes, Size = size, Source = "github" });
    }
    catch { return null; }
}

/// <summary>读取 update.json（http(s) 直链或本地 / 共享盘路径）。</summary>
private static async Task<UpdateInfo?> CheckManifestAsync(string manifestUrl, CancellationToken ct)
{
    try
    {
        string json;
        if (manifestUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            using var hc = NewClient(TimeSpan.FromSeconds(20));
            json = await hc.GetStringAsync(manifestUrl, ct).ConfigureAwait(false);
        }
        else
        {
            string path = manifestUrl.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                ? new Uri(manifestUrl).LocalPath
                : manifestUrl;
            if (!File.Exists(path)) return null;
            json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        }
        var info = JsonSerializer.Deserialize<UpdateInfo>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (info == null || string.IsNullOrWhiteSpace(info.Version)) return null;

        if (Platform.IsAndroid)
        {
            // 官方清单把安卓包单列一段：{"android":{"arm64":{"file":"…apk","sha256":"…"},"x64":{…}}}。
            // 有就按本机 ABI 取（file 是 /dl/ 下的文件名），没有才回落到顶层 url。
            if (TryPickAndroidAsset(json, out string apkUrl, out string apkSha, out long apkSize))
            {
                info.Url = apkUrl;
                info.Sha256 = apkSha;
                info.Size = apkSize;
                if (string.IsNullOrWhiteSpace(info.Source)) info.Source = "official";
            }
            // 安卓只吃整包 APK：清单里写的是 Windows 安装器（网络安装器）时判为
            // 「这条线路没有安卓包」，让上层回退到 GitHub / Gitee 的 assets（那边按 ABI 挑 apk）。
            if (string.IsNullOrWhiteSpace(info.Url) ||
                !info.Url.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) return null;
        }
        if (string.IsNullOrWhiteSpace(info.Url)) return null;
        // 清单里既可以直接写 build / code 字段，也可以只在 notes 里带那一行标记，两种都认
        WithBuildMarker(info);
        return IsUpgrade(info) ? info : null;
    }
    catch { return null; }
}

/// <summary>从官方清单的 android 段里挑本机 ABI 的整包 APK。</summary>
private static bool TryPickAndroidAsset(string json, out string url, out string sha, out long size)
{
    url = ""; sha = ""; size = 0;
    try
    {
        string abi = Platform.Rid.EndsWith("arm64", StringComparison.OrdinalIgnoreCase) ? "arm64" : "x64";
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
        if (!doc.RootElement.TryGetProperty("android", out var and) || and.ValueKind != JsonValueKind.Object)
            return false;
        if (!and.TryGetProperty(abi, out var slot) || slot.ValueKind != JsonValueKind.Object) return false;

        string direct = slot.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String
            ? u.GetString() ?? "" : "";
        string file = slot.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String
            ? f.GetString() ?? "" : "";
        // file 是相对 /dl/ 的文件名；url 是完整地址（两者都写时以 url 为准）
        url = direct.Length > 0 ? direct
            : file.Length > 0 ? OfficialDownloadBase + file
            : "";
        if (slot.TryGetProperty("sha256", out var sh) && sh.ValueKind == JsonValueKind.String)
            sha = (sh.GetString() ?? "").Trim();
        if (slot.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long szv)) size = szv;
        return url.Length > 0;
    }
    catch { return false; }
}

/// <summary>把 Release 的 tag 规范化成版本号（去掉开头的 v）—— 界面上到处都会再补一个 "v"，不规范化就会显示成 "vv1.0.11"。</summary>
public static string NormalizeVersion(string tag)
{
    string t = (tag ?? "").Trim();
    return t.Length > 1 && (t[0] == 'v' || t[0] == 'V') ? t[1..] : t;
}

/// <summary>版本比较（支持 1.0.0 / 1.0.0.0 / v1.0.0 / 3.0.3-alpha 形式）。</summary>
public static bool IsNewer(string remote, string local)
{
    static (int[] Nums, string Pre) Parse(string s)
    {
        var nums = new List<int>();
        string pre = "";
        foreach (string part in (s ?? "").TrimStart('v', 'V').Split('.', '-', '+'))
        {
            string digits = new string(part.TakeWhile(char.IsDigit).ToArray());
            if (digits.Length == 0 && part.Length > 0 && pre.Length == 0) pre = part;   // 3.0.3-alpha 里的 alpha
            nums.Add(int.TryParse(digits, out int n) ? n : 0);
        }
        return (nums.ToArray(), pre);
    }
    var (rn, rp) = Parse(remote);
    var (ln, lp) = Parse(local);
    int len = Math.Max(rn.Length, ln.Length);
    for (int i = 0; i < len; i++)
    {
        int r = i < rn.Length ? rn[i] : 0, l = i < ln.Length ? ln[i] : 0;
        if (r != l) return r > l;
    }
    if (rp.Length == 0 && lp.Length > 0) return true;    // 正式版 >预发布版
    if (rp.Length > 0 && lp.Length == 0) return false;
    return string.CompareOrdinal(rp, lp) > 0;
}

/// <summary>本机平台的更新包文件名（Windows 是 Setup.exe，安卓是 apk，Unix 是 core 的 tar.gz）。</summary>
public static string InstallerFileName =>
    Platform.IsWindows ? "deepsleep-Setup.exe"
    : Platform.IsAndroid ? "deepsleep-update.apk"
    : "deepsleep-core.tar.gz";

/// <summary>远端这份更新是不是比本机新。 先比版本号；版本号相同时比内部构建号 —— 这就是「版本号不动、只改构建号」 也能把更新推下去的关键。</summary>
public static bool IsUpgrade(UpdateInfo? info)
{
    if (info == null || string.IsNullOrWhiteSpace(info.Version)) return false;
    if (IsNewer(info.Version, CurrentVersion)) return true;
    if (!SameVersion(info.Version, CurrentVersion)) return false;
    return info.Build > 0 && info.Build > CurrentBuild;
}

/// <summary>两个版本号是不是同一条线上的同一版本。</summary>
public static bool SameVersion(string a, string b)
{
    if (!string.Equals(VersionOnly(CleanVersion(NormalizeVersion(a))),
                       VersionOnly(CleanVersion(NormalizeVersion(b))),
                       StringComparison.OrdinalIgnoreCase)) return false;
    bool pa = (a ?? "").Contains('-'), pb = (b ?? "").Contains('-');
    return pa == pb;
}

/// <summary>从发布说明里读出内部构建标记，读完把那一行从说明里去掉。</summary>
private static UpdateInfo WithBuildMarker(UpdateInfo info)
{
    string notes = info.Notes ?? "";
    if (notes.Length == 0) return info;
    var m = System.Text.RegularExpressions.Regex.Match(notes,
        @"(?im)^[ \t]*build[ \t]*[:：][ \t]*v?([0-9][0-9.]*)[ \t]*(?:[·•|,，][ \t]*)?(?:code[ \t]*[:：][ \t]*)?\(?([A-Za-z][A-Za-z0-9._\-]*)?\)?[ \t\r]*$");
    if (!m.Success) return info;
    if (info.Build <= 0) info.Build = BuildOf(m.Groups[1].Value);
    if (string.IsNullOrWhiteSpace(info.Code) && m.Groups[2].Success)
        info.Code = m.Groups[2].Value.Trim();
    info.Notes = System.Text.RegularExpressions.Regex
        .Replace(notes, @"(?im)^[ \t]*build[ \t]*[:：][ \t]*v?[0-9][0-9.]*.*$", "").Trim();
    return info;
}

/// <summary>远端这次构建的显示名：3.2.3 · nebula.4（缺代号/构建号时自动退化，够老客户端用）。</summary>
public static string DisplayOf(UpdateInfo? info)
{
    if (info == null) return "";
    if (info.Code.Length > 0)
        return info.Build > 0 ? $"{info.Version} · {info.Code}.{info.Build}" : $"{info.Version} · {info.Code}";
    return info.Build > 0 ? $"{info.Version} · b{info.Build}" : info.Version;
}

/// <summary>这个 Release 资产是不是本机平台可用的安装包。</summary>
private static bool IsInstallerAsset(string name)
    => IsInstallerAssetFor(name, Platform.IsWindows, Platform.IsAndroid, Platform.Rid, Platform.IsMacOS);

/// <summary>平台参数化的资产筛选：参数化是为了能在非安卓机器上直接自检（见 worktmp/otaselect）。</summary>
internal static bool IsInstallerAssetFor(string name, bool windows, bool android, string rid, bool macos)
{
    string n = Path.GetFileName(name);
    if (windows)
    {
        // 只认 .exe；合并器（deepsleep-merge-setup.exe）是给 Gitee 分片用户手动拼包用的，
        // 绝不能被 OTA 当成安装包下载执行 —— 以前只判断 EndsWith(".exe")，它也符合，就会被误选。
        if (!n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        return !n.Contains("merge-setup", StringComparison.OrdinalIgnoreCase);
    }
    if (android)
    {
        // 安卓只认整包 APK。带 installer 字样的「网络安装器」是给新设备首次安装用的
        // （它自己再去下载完整包），OTA 直接下它等于装了个下载器，必须排除。
        if (!n.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) return false;
        string t0 = n.ToLowerInvariant();
        if (t0.Contains("installer") || t0.Contains("merge")) return false;
        // 只认本机 ABI 那一份：deepsleep-4.0.0-android-arm64.apk / -android-x64.apk
        return t0.Contains(rid);
    }
    if (!name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) return false;
    string t = name.ToLowerInvariant();
    // 认本机平台 + 架构那一份：linux-x64 / linux-arm64 / osx-arm64 / osx-x64
    if (!t.Contains(rid)) return false;
    return macos || t.Contains("linux");
}

/// <summary>给候选安装包打分（分越高越优先）。</summary>
private static int PlatformScore(string name)
    => PlatformScoreFor(name, Platform.IsWindows, Platform.IsAndroid);

/// <summary>平台参数化的打分（同样为了自检）。</summary>
internal static int PlatformScoreFor(string name, bool windows, bool android)
{
    string n = name.ToLowerInvariant();
    int score = 0;
    if (n.Contains("deepsleep")) score += 2;
    if (windows)
    {
        if (n.Contains("setup")) score += 4;
        if (n.Contains("install")) score += 1;
    }
    else if (android)
    {
        // 名字里带 android 且 ABI 对得上的一律优先；带 installer 的降权（正常情况下已经被筛掉了）
        if (n.Contains("android")) score += 3;
        if (n.Contains("installer")) score -= 5;
    }
    else
    {
        if (n.Contains("core")) score += 4;
    }
    return score;
}

public static string DownloadDir => Path.Combine(Path.GetTempPath(), "deepsleep-update");

/// <summary>这次更新的专属下载目录（版本号 + SHA256 前 8 位）。</summary>
public static string DownloadDirFor(UpdateInfo info)
{
    var keep = new List<char>();
    foreach (char c in NormalizeVersion(info.Version))
        if (char.IsLetterOrDigit(c) || c == '.' || c == '-') keep.Add(c);
    string tag = new string(keep.ToArray());
    if (tag.Length == 0) tag = "unknown";
    string sha8 = "";
    if (!string.IsNullOrWhiteSpace(info.Sha256) && info.Sha256.Trim().Length >= 8)
        sha8 = new string(info.Sha256.Trim().ToLowerInvariant().Take(8).Where(char.IsLetterOrDigit).ToArray());
    return Path.Combine(DownloadDir, sha8.Length > 0 ? tag + "-" + sha8 : tag);
}

/// <summary>走 Gitee 时的最低速度兜底（KB/s）：跟探针实测速度的三分之一取大者。</summary>
private const double GiteeMinKbpsFloor = 60;
/// <summary>Gitee 下载中途"多久没数据"算卡住（秒），超了就换源。</summary>
private const int GiteeStallSeconds = 20;
/// <summary>GitHub 直连 / 加速镜像的卡住判定（跨境容易抽风，给宽一点）。</summary>
private const int HttpStallSeconds = 45;

/// <summary>下载更新包到临时目录，带进度回调；若清单提供 sha256 则校验。</summary>
/// <param name="onStatus">给界面看的文字状态（走的哪个源、有没有自动换源）。</param>
/// <param name="preferGitee">Gitee 优先线路（ 设置里的「更新线路」）。GitHub 线路传 false：
/// 下载阶段不再尝试 Gitee（哪怕检查结果里带了 Gitee 地址），严格服从用户设置。</param>
public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress,
                                               CancellationToken ct = default, Action<string>? onStatus = null,
                                               bool preferGitee = true)
{
    string destDir = DownloadDirFor(info);
    Directory.CreateDirectory(destDir);
    string dest = Path.Combine(destDir, InstallerFileName);
    CleanStaleDownloads(destDir);

    // ① Gitee 优先线路（默认， 设置里可切成 GitHub 线路）：只要 Gitee 上有同一个版本，就直接从 Gitee 下，
    // 不再跟 GitHub 探速比快慢（国内 Gitee 快一个数量级
    string? giteeUrl = info.PartUrls.Count > 0
        ? info.PartUrls[0]
        : (IsGiteeUrl(info.MirrorUrl) ? info.MirrorUrl
           : (IsGiteeUrl(info.Url) ? info.Url : null));   // Linux 上 Gitee 选中的是 tar.gz，整包地址就是 info.Url
    bool giteeOnly = info.GiteeOnly;
    // 显式填的 Gitee 更新源（GiteeOnly）永远尊重；其余情况看线路设置：
    // GitHub 线路（preferGitee=false）时就算检查结果里带了 Gitee 地址也不走 —— 服从用户设置。
    if (!preferGitee && !giteeOnly) giteeUrl = null;
    Exception? giteeError = null;
    if (giteeUrl != null)
    {
        // 不探速了，就没有"实测速度的三分之一"可用，只留保底门槛；卡住检测（GiteeStallSeconds）照旧
        const double minKbps = GiteeMinKbpsFloor;
        if (!giteeOnly) onStatus?.Invoke("正在从 Gitee 下载（Gitee 优先线路，不探速比快慢）…");
        try
        {
            // Gitee 单附件放不下整包时那边切成 part1/part2…：逐片下齐再拼回整包；
            // 片没下成、或者中途卡住/太慢，就退回下面的 GitHub 流程（照样按官方 SHA256 校验）
            if (info.PartUrls.Count > 0)
            {
                onStatus?.Invoke($"正在从 Gitee 下载分片（{info.PartUrls.Count} 片一起下，下齐后拼回整包）…");
                return await DownloadPartsAsync(info, dest, progress, ct, onStatus, minKbps).ConfigureAwait(false);
            }
            onStatus?.Invoke("正在从 Gitee 下载整包…");
            // 用 giteeUrl 而不是 info.MirrorUrl：Linux/macOS 走"显式 Gitee 更新源"时选中的是
            // tar.gz，地址就在 info.Url 上，MirrorUrl 是空的 —— 传空地址会让下载直接抛异常。
            return await DownloadOnceAsync(info, giteeUrl, dest, progress, ct, true,
                                           GiteeStallSeconds, minKbps, null, onStatus, "Gitee")
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            giteeError = ex;
            if (giteeOnly) throw;                 // 更新源只填了 Gitee：没有别的路可退
            CleanParts(dest);
            onStatus?.Invoke("Gitee 没下成，回退 GitHub：" + ex.Message);
        }
    }
    // 本地文件 / 共享盘：直接复制
    if (!info.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
    {
        string srcPath = info.Url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            ? new Uri(info.Url).LocalPath
            : info.Url;
        if (!File.Exists(srcPath)) throw new FileNotFoundException("找不到更新包：" + srcPath);
        long totalBytes = new FileInfo(srcPath).Length;
        using (var srcFile = File.OpenRead(srcPath))
        using (var dstFile = File.Create(dest))
        {
            var buf = new byte[81920];
            long read = 0;
            int n;
            while ((n = await srcFile.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await dstFile.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                read += n;
                progress?.Report(Math.Min(100.0, read * 100.0 / totalBytes));
            }
        }
        VerifyHash(dest, info.Sha256);
        return dest;
    }

    // ② GitHub：直连 → 国内加速镜像，都支持断点续传；Gitee 上面已经试过，不再重复放进来
    Exception? lastError = null;
    int tries = 0;
    foreach (string candidate in BuildCandidates(info))
    {
        if (IsGiteeUrl(candidate)) continue;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            tries++;
            try
            {
                onStatus?.Invoke(tries == 1
                    ? "正在从 GitHub 下载更新包…"
                    : $"正在重试（{CandidateName(candidate)}，第 {tries} 次）…");
                return await DownloadOnceAsync(info, candidate, dest, progress, ct, true,
                                               HttpStallSeconds, 0, null, onStatus,
                                               tries == 1 ? "GitHub" : CandidateName(candidate))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                if (ex is InvalidDataException)
                {
                    // 内容本身不对（下回来是 JSON、或者哈希对不上）：残件不能续传，删掉重来
                    try { if (File.Exists(dest)) File.Delete(dest); } catch { }
                }
                onStatus?.Invoke("这一路没成，换下一个源重试：" + ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1.5 * attempt), ct).ConfigureAwait(false);
            }
        }
    }
    string giteeNote = giteeError == null ? "" : $"\nGitee 那边也没下成：{giteeError.Message}";
    throw new InvalidDataException(
        $"更新包下载失败（直连 + {Mirrors.Count} 个国内镜像共试了 {tries} 次）：{lastError?.Message}{giteeNote}", lastError);
}

/// <summary>是不是 Gitee 上的地址（国内源，境外可能很慢）。</summary>
private static bool IsGiteeUrl(string url) =>
    url.Contains("gitee.com/", StringComparison.OrdinalIgnoreCase);

/// <summary>给状态文案用的源名字。</summary>
private static string CandidateName(string url)
{
    try
    {
        string host = new Uri(url).Host;
        return host.Contains("github", StringComparison.OrdinalIgnoreCase) ? "GitHub 直连" : "国内加速镜像 " + host;
    }
    catch { return "候选地址"; }
}

/// <summary>清掉别的版本/别的源留下来的下载残件：这次不用它们了，留着白占几百 MB， 更怕哪天被当成"半截包"接着续传，拼出一坨 SHA256 永远对不上的东西。</summary>
private static void CleanStaleDownloads(string keepDir)
{
    try
    {
        if (!Directory.Exists(DownloadDir)) return;
        foreach (string d in Directory.GetDirectories(DownloadDir))
            if (!string.Equals(d.TrimEnd('\\'), keepDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                try { Directory.Delete(d, true); } catch { }
        // 老版本直接堆在根目录里的那种残件（没下完的 deepsleep-Setup.exe / .partN）
        foreach (string f in Directory.GetFiles(DownloadDir, "deepsleep-Setup*"))
            try { File.Delete(f); } catch { }
    }
    catch { }
}

/// <summary>清掉 Gitee 分片留下的临时文件（deepsleep-Setup.exe.part1、.part2…）。</summary>
private static void CleanParts(string dest)
{
    try
    {
        string dir = Path.GetDirectoryName(dest)!;
        foreach (string f in Directory.GetFiles(dir, Path.GetFileName(dest) + ".part*"))
            try { File.Delete(f); } catch { }
    }
    catch { }
}

/// <summary>带「卡住检测」的读取：超过 stallSeconds 一个字节都没来，就当这个源不行（抛 TimeoutException）。</summary>
private static async Task<int> ReadWithStallAsync(Stream src, byte[] buffer, CancellationToken userCt,
                                                 CancellationTokenSource stallCts, int stallSeconds)
{
    stallCts.CancelAfter(TimeSpan.FromSeconds(stallSeconds));
    try
    {
        return await src.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (!userCt.IsCancellationRequested)
    {
        throw new TimeoutException($"{stallSeconds} 秒没收到数据（连接像是卡住了）");
    }
}

/// <summary>国内可用的 GitHub 下载加速镜像（前缀式）。直连失败或中断时按顺序回退， 内容与文件名都不变，最后照样用官方 SHA256 校验，不牺牲安全性。</summary>
public static IReadOnlyList<string> Mirrors { get; } = new[]
{
    "https://ghproxy.net/",
    "https://gh-proxy.com/",
    "https://hub.gitmirror.com/",
};

/// <summary>候选下载地址：Gitee 镜像（国内直连最快）→ 原地址 → GitHub 加速镜像。</summary>
private static List<string> BuildCandidates(UpdateInfo info)
{
    var list = new List<string>();
    if (!string.IsNullOrWhiteSpace(info.MirrorUrl) &&
        !info.MirrorUrl.Equals(info.Url, StringComparison.OrdinalIgnoreCase))
        list.Add(info.MirrorUrl);
    string url = info.Url;
    list.Add(url);
    bool isReleaseDownload =
        url.Contains("github.com/", StringComparison.OrdinalIgnoreCase) &&
        url.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase);
    if (!isReleaseDownload)
    {
        // 整包地址本身就是 Gitee（Gitee 优先线路）：Gitee 下不成时，用发布时按 tag 拼好的
        // GitHub 直链 + 加速镜像接着试。以前这里直接 return，Gitee 一挂就"共试了 0 次"。
        foreach (string f in info.FallbackUrls)
            if (f.Length > 0 && !list.Contains(f)) list.Add(f);
        return list;
    }
    foreach (string m in Mirrors)
    {
        if (url.StartsWith(m, StringComparison.OrdinalIgnoreCase)) continue;
        list.Add(m + url);
    }
    return list;
}

/// <summary>从下载地址里取资产文件名（Gitee / GitHub 格式一样，取路径最后一段）。</summary>
private static string AssetNameFromUrl(string url)
{
    try
    {
        string path = new Uri(url).AbsolutePath;
        int slash = path.LastIndexOf('/');
        string name = slash >= 0 ? path[(slash + 1)..] : path;
        return Uri.UnescapeDataString(name);
    }
    catch { return ""; }
}

/// <summary>按 tag + 资产名拼出 GitHub 直链候选（含加速镜像）：Gitee 快路径没经过 GitHub API， 手里只有 Gitee 地址，回退时得靠这个拼出 GitHub 那边的同一份资产。</summary>
private static List<string> GitHubDirectCandidates(string owner, string repo, UpdateInfo info)
{
    var list = new List<string>();
    string name = System.Text.RegularExpressions.Regex.Replace(
        AssetNameFromUrl(info.Url), @"\.part\d+$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    if (name.Length == 0) return list;
    string ver = NormalizeVersion(info.Version);
    if (ver.Length == 0) return list;
    string url = $"https://github.com/{owner}/{repo}/releases/download/v{ver}/{name}";
    list.Add(url);
    foreach (string m in Mirrors) list.Add(m + url);
    return list;
}

/// <summary>下载一次（支持断点续传）：网络中断留下的残件下次接着下，内容不对才算失败。</summary>
/// <param name="jsonProbe">开头像 JSON 就判失败（防止把 API 元数据当成安装包下回来）；分片用不上。</param>
/// <param name="stallSeconds">超过这么多秒没数据就判失败（0 = 不检测）。</param>
/// <param name="minKbps">下载满 15 秒后平均速度低于这个值就判失败换源（0 = 不设门槛）。</param>
private static async Task<string> DownloadOnceAsync(UpdateInfo info, string url, string dest,
                                                   IProgress<double>? progress, CancellationToken ct,
                                                   bool jsonProbe = true, int stallSeconds = 0, double minKbps = 0,
                                                   Action<DownloadTick>? onTick = null, Action<string>? onStatus = null,
                                                   string label = "")
{
    long have = File.Exists(dest) ? new FileInfo(dest).Length : 0;
    if (info.Size > 0 && have >= info.Size) have = 0;   // 已经下满却仍被判失败 → 从头重下

    using (var hc = NewClient(TimeSpan.FromMinutes(30)))
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            // API 资产必须显式要二进制，否则会返回 JSON 元数据（之前只 Clear 了 Accept，导致下回来 1441 字节的 JSON）
            req.Headers.Accept.Clear();
            req.Headers.Accept.ParseAdd("application/octet-stream");
        }
        if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);

        using var resp = await hc.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        bool append = have > 0 && (int)resp.StatusCode == 206;   // 206 = 服务器同意续传
        long start = append ? have : 0;
        long? remain = resp.Content.Headers.ContentLength;
        long goal = info.Size > 0 ? info.Size : start + (remain ?? 0);

        using (Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        using (var dst = new FileStream(dest, append ? FileMode.Append : FileMode.Create,
                                        FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[262144];
            long read = start;
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var clock = Stopwatch.StartNew();
            long lastStatusMs = Environment.TickCount64;
            while (true)
            {
                int n = stallSeconds > 0
                    ? await ReadWithStallAsync(src, buffer, ct, stallCts, stallSeconds).ConfigureAwait(false)
                    : await src.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n <= 0) break;
                await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                read += n;
                if (goal > 0) progress?.Report(Math.Min(99.9, read * 100.0 / goal));
                if (onTick != null || (onStatus != null && label.Length > 0))
                {
                    var tick = new DownloadTick(read, start, goal, clock.Elapsed.TotalSeconds);
                    onTick?.Invoke(tick);
                    // 每秒刷一次"多快、还剩多久"——不然 0.8MB/s 下进度条看着像卡死了
                    if (onStatus != null && label.Length > 0 &&
                        Environment.TickCount64 - lastStatusMs >= 1000)
                    {
                        lastStatusMs = Environment.TickCount64;
                        onStatus(SpeedText(label, tick.Kbps, read, goal));
                    }
                }
                // 平均速度太低（境外连国内源就是这样）→ 早点判失败换源，别让人干等着
                if (minKbps > 0 && clock.Elapsed.TotalSeconds >= 15)
                {
                    double kbps = (read - start) / 1024.0 / clock.Elapsed.TotalSeconds;
                    if (kbps < minKbps)
                        throw new TimeoutException($"实际速度只有 {kbps:0} KB/s（低于 {minKbps:0} KB/s 门槛）");
                }
            }
        }
    }

    // 防御：如果下回来的还是 JSON（含 "release-assets"之类元数据），直接判失败
    if (jsonProbe)
    {
        using var head = File.OpenRead(dest);
        var probe = new byte[2];
        if (head.Read(probe, 0, 2) == 2 && probe[0] == (byte)'{' && probe[1] == (byte)'"')
            throw new InvalidDataException("下载到的不是安装包（是 JSON 元数据）");
    }
    long actualSize = new FileInfo(dest).Length;
    if (info.Size > 0 && actualSize != info.Size)
        throw new InvalidDataException($"下载不完整：官方 {info.Size} 字节，实际 {actualSize} 字节");
    VerifyHash(dest, info.Sha256);
    progress?.Report(100);
    return dest;
}

/// <summary>下载 Gitee 上的安装包分片（deepsleep-Setup.exe.part1/N）再拼回一个完整安装包。</summary>
private static async Task<string> DownloadPartsAsync(UpdateInfo info, string dest,
                                                     IProgress<double>? progress, CancellationToken ct,
                                                     Action<string>? onStatus = null, double minKbps = 0)
{
    int count = info.PartUrls.Count;
    long total = info.PartSizes.Sum();
    if (total <= 0) total = info.Size;

    var parts = new string[count];
    for (int i = 0; i < count; i++) parts[i] = dest + ".part" + (i + 1);

    // 并行下时每片只分到一部分带宽，单片的"太慢"门槛也要跟着降下来，别把还在跑的片误判成卡住
    double partMinKbps = count > 1 ? Math.Max(20, minKbps * 0.5) : minKbps;

    var partRead = new long[count];      // 每片已经下到多少字节
    var partKbps = new double[count];    // 每片的实时速度（KB/s）
    int finished = 0;                    // 下完几片（Gitee 不给附件大小时按片报进度）
    long lastStatusMs = 0;

    void Report(bool force = false)
    {
        long done = 0;
        for (int i = 0; i < count; i++) done += partRead[i];
        if (total > 0) progress?.Report(Math.Min(99.9, done * 100.0 / total));
        else progress?.Report(Math.Min(99.9, Volatile.Read(ref finished) * 100.0 / count));
        if (onStatus == null) return;
        long now = Environment.TickCount64;
        if (!force && now - lastStatusMs < 1000) return;
        lastStatusMs = now;
        double kbps = 0;
        for (int i = 0; i < count; i++) kbps += partKbps[i];
        onStatus(SpeedText(count > 1 ? $"Gitee 分片（{count} 片一起下）" : "Gitee 分片", kbps, done, total));
    }

    using var gate = new SemaphoreSlim(Math.Min(count, 3));   // 最多三路并发，别把源那边惹毛
    var errors = new Exception?[count];

    async Task DownloadOnePartAsync(int index)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long partSize = index < info.PartSizes.Count ? info.PartSizes[index] : 0;
            var partInfo = new UpdateInfo { Url = info.PartUrls[index], Size = partSize };
            Exception? lastError = null;

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await DownloadOnceAsync(partInfo, partInfo.Url, parts[index], null, ct, false,
                                            GiteeStallSeconds, partMinKbps,
                                            t =>
                                            {
                                                partRead[index] = t.Read;
                                                partKbps[index] = t.Kbps;
                                                Report();
                                            }).ConfigureAwait(false);
                    lastError = null;
                    partKbps[index] = 0;          // 这片下完了，速度不再计进合计
                    Interlocked.Increment(ref finished);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastError = ex;
                    partKbps[index] = 0;
                    // 卡住 / 太慢 → 留着残片下次续传；内容不对才删掉重下
                    if (ex is not TimeoutException)
                    {
                        try { if (File.Exists(parts[index])) File.Delete(parts[index]); } catch { }
                        partRead[index] = 0;
                    }
                    onStatus?.Invoke($"Gitee 分片 {index + 1}/{count} 第 {attempt} 次没成：{ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(1.5 * attempt), ct).ConfigureAwait(false);
                }
            }
            if (lastError != null) errors[index] = lastError;
            Report(true);
        }
        finally { gate.Release(); }
    }

    var tasks = new Task[count];
    for (int i = 0; i < count; i++)
    {
        int index = i;
        tasks[index] = DownloadOnePartAsync(index);
    }
    await Task.WhenAll(tasks).ConfigureAwait(false);

    for (int i = 0; i < count; i++)
        if (errors[i] != null)
            throw new InvalidDataException($"Gitee 分片 {i + 1}/{count} 下载失败：{errors[i]!.Message}", errors[i]);

    // 拼回整包（顺序必须和上传时一致，否则 SHA256 对不上）
    using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
    {
        foreach (string part in parts)
        {
            using var input = File.OpenRead(part);
            await input.CopyToAsync(output, 262144, ct).ConfigureAwait(false);
        }
    }
    foreach (string part in parts) { try { File.Delete(part); } catch { } }

    long actual = new FileInfo(dest).Length;
    if (info.Size > 0 && actual != info.Size)
        throw new InvalidDataException($"分片拼回来的安装包大小不对：官方 {info.Size} 字节，实际 {actual} 字节");
    VerifyHash(dest, info.Sha256);
    progress?.Report(100);
    return dest;
}

/// <summary>下载进度的一次采样：界面靠它算"现在多快、还剩多久"。</summary>
public readonly record struct DownloadTick(long Read, long Start, long Goal, double Seconds)
{
    public double Kbps => Seconds > 0.05 ? (Read - Start) / 1024.0 / Seconds : 0;
}

/// <summary>把速度 + 进度 + 预计剩余时间写成一行状态文案。</summary>
private static string SpeedText(string label, double kbps, long read, long goal)
{
    string speed = kbps >= 1024 ? (kbps / 1024.0).ToString("0.0") + " MB/s" : kbps.ToString("0") + " KB/s";
    var sb = new StringBuilder("正在从 ").Append(label).Append("下载… ").Append(speed);
    if (goal > 0)
    {
        sb.Append(" · 已下 ").Append(HumanSize(read)).Append(" / ").Append(HumanSize(goal));
        long left = goal - read;
        if (kbps > 5 && left > 0)
        {
            var t = TimeSpan.FromSeconds(left / 1024.0 / kbps);
            sb.Append(t.TotalMinutes >= 1
                ? $" · 剩余约 {(int)t.TotalMinutes} 分 {t.Seconds} 秒"
                : $" · 剩余约 {Math.Max(1, (int)Math.Round(t.TotalSeconds))} 秒");
        }
    }
    return sb.ToString();
}

/// <summary>字节数写成人看的大小。</summary>
private static string HumanSize(long bytes) => bytes >= 1048576
    ? (bytes / 1048576.0).ToString("0.0") + " MB"
    : Math.Max(0, bytes / 1024) + " KB";

/// <summary>SHA256 校验（清单未提供校验值时跳过）。</summary>
private static void VerifyHash(string file, string expectedHex)
{
    if (string.IsNullOrWhiteSpace(expectedHex)) return;
    using var fs = File.OpenRead(file);
    string actual = Convert.ToHexString(SHA256.HashData(fs));
    if (!actual.Equals(expectedHex.Trim(), StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException(
            $"更新包校验失败（SHA256 不匹配，已自动重下 {3} 次）：`n期望 {expectedHex.Trim().ToLowerInvariant()}`n实际 {actual.ToLowerInvariant()}`n文件大小 {new FileInfo(file).Length} 字节`n多半是下载被网络/代理截断，请重试，或到 Releases 页面手动下载安装包。");
}

/// <summary>安卓上真正拉起系统安装器的动作（由 DeepSleepAndroid 在启动时挂进来）。
/// 内核是 net10.0 类库，拿不到 Android API，只能留钩子。</summary>
public static Action<string>? AndroidInstallHook { get; set; }

/// <summary>应用更新：写一个临时批处理——等待当前程序退出 → 静默安装新版本到原目录 → 重新启动程序。</summary>
public static void ApplyAndRestart(string installerPath, string installDir, string exePath)
{
    BackupUserConfig(installDir);      // 升级前先把 config.json 备份一份
    Directory.CreateDirectory(DownloadDir);
    if (Platform.IsAndroid)
    {
        // 安卓没有「静默覆盖」：把下载好的完整 APK 交给系统安装器（PackageInstaller），
        // 用户在系统弹窗里点「更新」才会真正装。装完系统会杀掉本进程并拉起新版本。
        var hook = AndroidInstallHook;
        if (hook == null)
            throw new InvalidOperationException("安卓安装器未初始化：请重启应用后重试，或到官网下载 APK 手动安装。");
        hook(installerPath);
        return;
    }
    if (!Platform.IsWindows) { ApplyAndRestartUnix(installerPath, installDir, exePath); return; }
    string script = Path.Combine(DownloadDir, "apply-update.cmd");
    var sb = new StringBuilder();
    sb.AppendLine("@echo off");
    sb.AppendLine("chcp 65001 >nul");
    // 别用 timeout：脚本是无窗口跑的，timeout 会报"不支持输入重定向"直接返回，变成忙等；
    // ping 自己地址是唯一在所有 Windows 上都稳的"睡一会儿"
    sb.AppendLine("ping -n 3 127.0.0.1 >nul");
    sb.AppendLine("set /a _ds_wait=0");
    sb.AppendLine(":wait");
    sb.AppendLine("tasklist /fi \"IMAGENAME eq deepsleep.exe\" 2>nul | find /i \"deepsleep.exe\" >nul");
    sb.AppendLine("if errorlevel 1 goto install");
    // 最多等 30 秒：界面要是没能自己退（WebView2 异常、前端没发 quitApp），
    // 就强杀掉再来装，绝不能在这干等一整天（2.0.1 的坑）
    sb.AppendLine("set /a _ds_wait+=1");
    sb.AppendLine("if %_ds_wait% geq 20 goto kill");
    sb.AppendLine("ping -n 2 127.0.0.1 >nul");
    sb.AppendLine("goto wait");
    sb.AppendLine(":kill");
    sb.AppendLine("taskkill /f /im deepsleep.exe >nul 2>nul");
    sb.AppendLine("ping -n 3 127.0.0.1 >nul");
    sb.AppendLine(":install");
    sb.AppendLine("set /a _ds_try=0");
    sb.AppendLine(":try");
    sb.AppendLine("set /a _ds_try+=1");
    sb.AppendLine("start \"\" /wait \"" + installerPath + "\" --silent --dir \"" + installDir + "\" --no-desktop --no-launch");
    // 装失败（旧进程还占着 exe/dll，或 tasklist 被安全软件挡住误判）就再试一次，还不行就强杀重装 —— 反正不能停在这
    sb.AppendLine("if not errorlevel 1 goto ok");
    sb.AppendLine("if %_ds_try% geq 2 goto force");
    sb.AppendLine("ping -n 3 127.0.0.1 >nul");
    sb.AppendLine("goto try");
    sb.AppendLine(":force");
    sb.AppendLine("taskkill /f /im deepsleep.exe >nul 2>nul");
    sb.AppendLine("ping -n 4 127.0.0.1 >nul");
    sb.AppendLine("start \"\" /wait \"" + installerPath + "\" --silent --dir \"" + installDir + "\" --no-desktop --no-launch");
    sb.AppendLine(":ok");
    sb.AppendLine("start \"\" \"" + exePath + "\"");
    sb.AppendLine("del \"%~f0\"");
    File.WriteAllText(script, sb.ToString(), new UTF8Encoding(false));

    Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + script + "\"")
    {
        UseShellExecute = true,
        CreateNoWindow = true,
        WindowStyle = ProcessWindowStyle.Hidden,
    });
}

/// <summary>Linux / macOS：写一个 bash 脚本——等本进程退出 → 解包 tar.gz 覆盖安装目录 → 重新启动。</summary>
private static void ApplyAndRestartUnix(string installerPath, string installDir, string exePath)
{
    // Linux：这次更新落在用户级目录（系统装在 /opt 写不进去）时，把用户级启动项也指过去，
    // 否则菜单 / 终端里的 deepsleep 还是老的 /opt 版本，用户会以为"升级没生效"。
    if (Platform.IsLinux && string.Equals(installDir, Platform.LinuxAppsDir, StringComparison.Ordinal))
        WriteLinuxUserLaunchers(installDir);

    string script = Path.Combine(DownloadDir, "apply-update.sh");
    int pid = Environment.ProcessId;
    string dataDir = Platform.DefaultDataDir();
    string logPath = Path.Combine(dataDir, "update.log");
    // 只等"我们自己"这个 PID 退出。
    var sb = new StringBuilder();
    sb.AppendLine("#!/usr/bin/env bash");
    sb.AppendLine("sleep 2");
    sb.AppendLine("_ds_pid=" + pid);
    sb.AppendLine("_ds_wait=0");
    sb.AppendLine("while kill -0 \"$_ds_pid\" >/dev/null 2>&1; do");
    sb.AppendLine("  _ds_wait=$((_ds_wait+1))");
    sb.AppendLine("  if [ $_ds_wait -ge 20 ]; then kill -9 \"$_ds_pid\" >/dev/null 2>&1; break; fi");
    sb.AppendLine("  sleep 1");
    sb.AppendLine("done");
    sb.AppendLine("mkdir -p '" + installDir + "' >/dev/null 2>&1");
    sb.AppendLine("mkdir -p '" + dataDir + "' >/dev/null 2>&1");
    sb.AppendLine("_ds_log='" + logPath + "'");
    sb.AppendLine("echo \"[$(date)] OTA: 解包到 " + installDir + "\" >> \"$_ds_log\" 2>&1");
    sb.AppendLine("tar -xzf '" + installerPath + "' -C '" + installDir + "' >> \"$_ds_log\" 2>&1");
    sb.AppendLine("chmod +x '" + exePath + "' >> \"$_ds_log\" 2>&1");
    sb.AppendLine("_ds_launch='" + exePath + "'");
    sb.AppendLine("if [ ! -x \"$_ds_launch\" ]; then _ds_launch='" + installDir + "/deepsleep.sh'; fi");
    sb.AppendLine("echo \"[$(date)] OTA: 启动 $_ds_launch\" >> \"$_ds_log\" 2>&1");
    sb.AppendLine("if [ -x \"$_ds_launch\" ]; then nohup \"$_ds_launch\" >/dev/null 2>&1 & fi");
    sb.AppendLine("rm -f -- \"$0\"");
    File.WriteAllText(script, sb.ToString(), new UTF8Encoding(false));
    try
    {
        File.SetUnixFileMode(script,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    catch { /* 忽略 */ }

    Process.Start(new ProcessStartInfo("/bin/bash")
    {
        ArgumentList = { script },
        UseShellExecute = false,
        CreateNoWindow = true,
    });
}

/// <summary>Linux：把用户级启动项（~/.local/share/applications/deepsleep.desktop、~/.local/bin/deepsleep） 指向用户级自更新目录。</summary>
private static void WriteLinuxUserLaunchers(string appsDir)
{
    try
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string launch = Path.Combine(appsDir, "deepsleep.sh");

        string apps = Path.Combine(home, ".local", "share", "applications");
        Directory.CreateDirectory(apps);
        var desktop = new StringBuilder();
        desktop.AppendLine("[Desktop Entry]");
        desktop.AppendLine("Type=Application");
        desktop.AppendLine("Name=deepsleep");
        desktop.AppendLine("Name[zh_CN]=deepsleep");
        desktop.AppendLine("GenericName=AI assistant");
        desktop.AppendLine("Comment=Cross-platform AI assistant that can edit files, run commands and search the web");
        desktop.AppendLine("Comment[zh_CN]=能读写文件、跑命令、搜网络、做深度研究的跨平台 AI 助手");
        desktop.AppendLine("Exec=" + launch + " %U");
        desktop.AppendLine("Icon=deepsleep");
        desktop.AppendLine("Terminal=false");
        desktop.AppendLine("Categories=Utility;Development;");
        desktop.AppendLine("Keywords=AI;assistant;agent;");
        desktop.AppendLine("StartupWMClass=deepsleep");
        File.WriteAllText(Path.Combine(apps, "deepsleep.desktop"), desktop.ToString(), new UTF8Encoding(false));

        // ~/.local/bin/deepsleep：终端里敲 deepsleep 也走新版本（Debian 默认 PATH 含 ~/.local/bin）
        string bin = Path.Combine(home, ".local", "bin");
        Directory.CreateDirectory(bin);
        string shim = "#!/bin/sh\n# deepsleep: 优先启动用户级自更新版本\nexec \"" + launch + "\" \"$@\"\n";
        string shimPath = Path.Combine(bin, "deepsleep");
        File.WriteAllText(shimPath, shim, new UTF8Encoding(false));
        try
        {
            File.SetUnixFileMode(shimPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch { }
    }
    catch { }
}

/// <summary>升级前把 data\config.json 备份成 data\config.json.bak。</summary>
public static string? BackupUserConfig(string installDir)
{
    try
    {
        string src = Path.Combine(installDir, "data", "config.json");
        if (!File.Exists(src)) return null;
        string bak = src + ".bak";
        File.Copy(src, bak, true);
        return bak;
    }
    catch { return null; }
}
}

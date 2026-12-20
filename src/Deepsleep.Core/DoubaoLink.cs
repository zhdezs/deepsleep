using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Collections.Concurrent;

namespace TrollWrangler;

/// <summary>
/// 本机豆包客户端（豆包本体）的发现 + 模型清单提取。
///
/// 背景：用户说的「豆包 CLI」就是本机装的豆包桌面客户端，不是单独的命令行工具。
/// 豆包本体是 Electron 程序，没有对外的一次性问答 CLI，也没有标准的 /v1/models 接口：
/// 它监听的本地端口是私有 RPC（REST 路径一律 404），所以没法像 OpenAI 那样联网拉模型。
/// 但豆包本体会把「当前账号能用的模型」写进它自己的缓存和会话轨迹里：
///   - User Data\Profile *\Code Cache\js\*  （前端代码里内嵌的模型目录）
///   - User Data\Profile *\.doubao\agent_mode\...\trajectory.jsonl （实际跑过的模型）
/// 这个文件就是从这些本地数据里把模型 ID 提取出来，去重、打分、排序，让 DeepSleep 能
/// 「自动连豆包、拉到模型」。只读，不改豆包的任何文件、不碰登录凭据。
///
/// 注意：拉到的模型 ID 属于火山方舟体系，真要调用仍需用户在「绑定平台」里配方舟地址+Key；
/// 这一步在本文件之外由设置页提示。这里只负责「豆包支持哪些模型」。
/// </summary>
public static class DoubaoLink
{
    public const string Site = "https://www.doubao.com/";
    public const string ArkChatUrl = "https://ark.cn-beijing.volces.com/api/v3/chat/completions";
    public const string ArkModelsUrl = "https://ark.cn-beijing.volces.com/api/v3/models";

    public sealed record Info(string Path, string Version, string UserData, bool Running)
    {
        public bool Installed => Path.Length > 0;
    }

    public sealed class ModelItem
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public string Kind { get; set; } = "chat";
    }

    public sealed record ModelsResult(List<ModelItem> Models, string Source, int FilesScanned);

    // 扫豆包上万个小文件很慢（冷启动实测 10 秒）。模型目录一天也变不了几次，
    // 所以进程内缓存 6 小时：首次拉慢一点，之后秒开；force=true 才强制重扫。
    private static ModelsResult? _cached;
    private static DateTime _cachedAt = DateTime.MinValue;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

    private static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string DoubaoRoot => Path.Combine(LocalAppData, "Doubao");

    /// <summary>找豆包本体：启动器 → app 目录里的真 exe。版本取 manifest.json 的 version。</summary>
    public static Info Detect()
    {
        string root = DoubaoRoot;
        string launcher = Path.Combine(root, "Application", "Doubao.exe");
        string appExe = Path.Combine(root, "Application", "app", "Doubao.exe");
        string exe = File.Exists(launcher) ? launcher : (File.Exists(appExe) ? appExe : "");

        string version = "";
        try
        {
            string manifest = Path.Combine(root, "Application", "app", "manifest.json");
            if (File.Exists(manifest))
            {
                string text = File.ReadAllText(manifest);
                var m = Regex.Match(text, "\"version\"\\s*:\\s*\"([^\"]+)\"");
                if (m.Success) version = m.Groups[1].Value;
            }
        }
        catch { }
        if (version.Length == 0 && exe.Length > 0)
        {
            try { version = FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? ""; } catch { }
        }

        string userData = Path.Combine(root, "User Data");
        if (!Directory.Exists(userData)) userData = "";

        bool running = false;
        try
        {
            foreach (var p in Process.GetProcessesByName("Doubao"))
            {
                running = true;
                p.Dispose();
                break;
            }
        }
        catch { }

        return new Info(exe, version.Trim(), userData, running);
    }

    /// <summary>
    /// 从豆包本体的本地缓存里提取模型清单。扫描 User Data 下的 Code Cache/js 与
    /// .doubao/agent_mode 会话轨迹，正则抓模型 ID，按「带家族前缀 + 出现次数」打分排序。
    /// 完全只读；扫不到就返回空列表，由调用方回退到内置清单。
    /// </summary>
    public static ModelsResult FetchModels(bool cached = true)
    {
        if (cached && _cached != null && DateTime.UtcNow - _cachedAt < CacheTtl)
            return _cached;

        var info = Detect();
        var models = new Dictionary<string, (int hits, string kind)>(StringComparer.OrdinalIgnoreCase);
        int files = 0;

        // 模型 ID 的严格特征：必须以已知「模型家族」开头，且家族后面紧跟的段里
        // 至少含一个数字版本号（seed-2-1、v4-1、5-2、k3-1-pro、260628 等）。
        // 这样能把 CSS 类名（ark-ai-btn、doubao-design、bot-chat-id）全部排除掉。
        var rx = new Regex(
            @"\b(doubao-(?:seed|seedance|seedream|speech|tts|streaming|realtime|recording|audio|voice)-[a-z0-9][a-z0-9-]*|deepseek-v[0-9][a-z0-9-]*|glm-[0-9][a-z0-9.-]*|kimi-k[0-9][a-z0-9-]*|qwen-[a-z0-9-]*[0-9][a-z0-9-]*)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        if (info.UserData.Length > 0 && Directory.Exists(info.UserData))
        {
            // 豆包 User Data 下有上万个小文件（Code Cache 的 V8 字节码缓存）。
            // 先按字节做一次廉价预筛：只有含模型家族标记的才读出来解析，避免无谓 IO。
            byte[][] markers =
            {
                System.Text.Encoding.ASCII.GetBytes("doubao-seed"),
                System.Text.Encoding.ASCII.GetBytes("doubao-seedance"),
                System.Text.Encoding.ASCII.GetBytes("doubao-seedream"),
                System.Text.Encoding.ASCII.GetBytes("deepseek-v"),
            };
            var candidates = new List<string>();
            try
            {
                foreach (string p in Directory.EnumerateFiles(info.UserData, "*", SearchOption.AllDirectories))
                {
                    string low = p.ToLowerInvariant();
                    bool candidate =
                        (low.Contains("code cache") && low.EndsWith("_0")) ||
                        (low.EndsWith(".jsonl") && (low.Contains("trajectory") || low.Contains(".doubao"))) ||
                        low.EndsWith("cloud_config.json");
                    if (candidate) candidates.Add(p);
                }
            }
            catch { }

            // 上万个文件逐个读很慢（实测串行 20s），并行读把首拉压到几秒；
            // 结果还有 6 小时进程内缓存兜底，用户不会每次都等。
            var hitBag = new ConcurrentBag<string>();
            Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = 24 }, p =>
            {
                try
                {
                    var fi = new FileInfo(p);
                    if (fi.Length == 0 || fi.Length > 8L * 1024 * 1024) return;
                    int n = (int)Math.Min(fi.Length, 512L * 1024);
                    var head = new byte[n];
                    using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        int read = 0;
                        while (read < n)
                        {
                            int got = fs.Read(head, read, n - read);
                            if (got == 0) break;
                            read += got;
                        }
                    }
                    if (markers.Any(mk => Contains(head, mk))) hitBag.Add(p);
                }
                catch { }
            });
            var filesToScan = hitBag.ToList();

            // V8 缓存是二进制，ASCII 模型 ID 用 Latin1 逐字节映射读进来又快又准
            // （UTF8 解码会产生大量替换字符，既慢又会把正则拖垮）。
            var latin1 = System.Text.Encoding.Latin1;
            foreach (string f in filesToScan)
            {
                string text;
                try { text = latin1.GetString(File.ReadAllBytes(f)); }
                catch { continue; }
                files++;
                foreach (Match m in rx.Matches(text))
                {
                    string id = m.Value.ToLowerInvariant().Trim('-');
                    if (!LooksLikeModel(id)) continue;
                    string kind = KindOf(id);
                    if (models.TryGetValue(id, out var prev))
                        models[id] = (prev.hits + 1, prev.kind);
                    else
                        models[id] = (1, kind);
                }
            }
        }

        // 同一模型常同时存在「无版本别名」和「带日期版本」两条：都保留，但带版本的排前面
        // （方舟调用要精确版本，别名可能漂移）。命中次数多的优先。
        var ordered = models
            .Select(kv => new ModelItem
            {
                Id = kv.Key,
                Label = LabelOf(kv.Key),
                Kind = kv.Value.kind,
            })
            .OrderByDescending(m => HasVersion(m.Id) ? 1 : 0)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToList();

        _cached = new ModelsResult(ordered, info.UserData.Length > 0 ? "豆包本体缓存" : "未检测到豆包缓存", files);
        _cachedAt = DateTime.UtcNow;
        return _cached;
    }

    /// <summary>字节数组里找子串（预筛用，比转成字符串再 IndexOf 快得多）。</summary>
    private static bool Contains(byte[] hay, byte[] needle)
    {
        if (needle.Length == 0 || needle.Length > hay.Length) return false;
        for (int i = 0; i <= hay.Length - needle.Length; i++)
        {
            bool same = true;
            for (int j = 0; j < needle.Length; j++)
                if (hay[i + j] != needle[j]) { same = false; break; }
            if (same) return true;
        }
        return false;
    }

    /// <summary>过滤掉不是模型的东西（路径片段、组件名等）。</summary>
    private static bool LooksLikeModel(string id)
    {
        if (id.Length < 6 || id.Length > 48) return false;
        // 明显是包名/组件名，不是模型
        if (id.EndsWith("-cli") || id.EndsWith("-sdk") || id.EndsWith("-api") ||
            id.EndsWith("-proxy") || id.EndsWith("-plugin") || id.EndsWith("-config")) return false;
        return true;
    }

    private static string KindOf(string id)
    {
        if (id.Contains("seedance") || id.Contains("video") || id.Contains("vidu")) return "video";
        if (id.Contains("seedream") || id.Contains("image") || id.Contains("draw")) return "image";
        if (id.Contains("tts") || id.Contains("speech") || id.Contains("voice") ||
            id.Contains("asr") || id.Contains("audio") || id.Contains("recording")) return "audio";
        return "chat";
    }

    /// <summary>带 6 位日期尾巴（260628）或其它版本后缀就算精确版本。</summary>
    private static bool HasVersion(string id)
        => Regex.IsMatch(id, @"-\d{6}");

    /// <summary>展示名：家族首字母大写，日期尾巴用括号，读起来清楚。</summary>
    private static string LabelOf(string id)
    {
        string label = id;
        var m = Regex.Match(id, @"^(.*?)-(\d{6}.*)$");
        if (m.Success) label = m.Groups[1].Value + " (" + m.Groups[2].Value + ")";
        return char.ToUpperInvariant(label[0]) + label.Substring(1);
    }
}

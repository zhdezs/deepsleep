using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TrollWrangler;

/// <summary>应用配置：持久化到 data/config.json。 含 API 档位的 key / 地址 / 模型名，以及本地 Ollama 模型名。</summary>
public sealed class AppConfig
{
    public string ApiKey { get; set; } = "";
    /// <summary>API 协议格式：openai / anthropic / gemini。</summary>
    public string ApiFormat { get; set; } = "openai";

    /// <summary>自定义请求体（JSON 对象）：合并进每次 chat 请求，同名覆盖、嵌套对象递归合并。
    /// 用来加官方没做的参数（top_k、safetySettings、metadata…），或临时压掉某个默认值。</summary>
    public string ExtraBody { get; set; } = "";
    public string ApiUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4/chat/completions";
    public string ApiModel { get; set; } = "glm-4-flash-250414";
    public bool ApiThinking { get; set; } = false;
    public string ReasoningEffort { get; set; } = "high";
    public string OllamaModel { get; set; } = "qwen2.5:1.5b";
    public string OllamaModelStrong { get; set; } = "qwen2.5:1.5b";
    public string OllamaUrl { get; set; } = "http://127.0.0.1:11434";
    public string ImageApiUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4/images/generations";
    public string ImageApiKey { get; set; } = "";
    public string ImageModel { get; set; } = "cogview-3-flash";
    public string VisionApiUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4/chat/completions";
    public string VisionApiKey { get; set; } = "";
    public string VisionModel { get; set; } = "glm-4.6v-flash";
    /// <summary>视频生成：默认智谱 CogVideoX-Flash（异步任务：提交拿 id → 轮询 async-result）。</summary>
    public string VideoApiUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4/videos/generations";
    /// <summary>查询地址模板（可选，含 {id}）。留空按智谱协议推导。</summary>
    public string VideoPollUrl { get; set; } = "";
    public string VideoApiKey { get; set; } = "";
    public string VideoModel { get; set; } = "cogvideox-flash";
    /// <summary>没填自己的 Key 时，自动使用内置免费 Key（和网页版同一把，智谱免费模型矩阵）。</summary>
    public bool UseFreeKey { get; set; } = true;
    public bool MultimodalMain { get; set; } = false;
    public string CounterApiUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4/chat/completions";
    public string CounterApiKey { get; set; } = "";
    public string CounterModel { get; set; } = "glm-4-flash-250414";
    public bool UseOllama { get; set; } = false;
    /// <summary>
    /// 语言：<c>zh</c>（默认）/ <c>en</c>。
    /// 它同时决定两件事：界面文案（ui/i18n.js 读它），以及模型收到的系统提示词语言
    /// （Agent.BuildModePrompt）。两者必须一致 —— 界面是英文、提示词还是中文的话，
    /// 模型会坚持用中文回答，用户看到的仍是中文。
    /// 空值按 zh 处理，老配置文件（没有这个字段）不受影响。
    /// </summary>
    public string Language { get; set; } = "zh";
    /// <summary>OTA 更新源：owner/repo（GitHub / Gitee 同名仓库）或 update.json 直链。</summary>
    public string UpdateUrl { get; set; } = "zhdezs/deepsleep";
    /// <summary>启动时自动检查更新。</summary>
    public bool AutoCheckUpdate { get; set; } = true;
    /// <summary>更新线路："gitee"（默认，国内快）或 "github"；客户端设置里可随时切换。</summary>
    public string UpdateSource { get; set; } = "gitee";
    /// <summary>是否把 Gitee 当优先线路（UpdateSource != "github"）。只读派生值，不写进配置文件。</summary>
    [JsonIgnore]
    public bool GiteeFirst => !string.Equals(UpdateSource, "github", StringComparison.OrdinalIgnoreCase);
    /// <summary>是否显示桌面鲸鱼桌宠。</summary>
    public bool PetEnabled { get; set; } = true;
    /// <summary>联网搜索 / 深度研究开关（）。默认开启，设置里可关；会持久化到 config.json。</summary>
    public bool WebSearch { get; set; } = true;
    /// <summary>上下文窗口上限（token）。0 = 跟随模型（从模型名里的 32k/128k 等推断）。</summary>
    public int CtxWindowOverride { get; set; } = 0;

    // Router 没有独立模型：主对话本身就在充当 Router（收消息、判定、派活），
    // 所以它用的就是主模型。以前这里有个 Router 绑定，结果是「主模型」被 Router 槽架空，
    // 界面上显示的模型和真正在跑的模型可以不是同一个 —— 已删除，旧配置里的 router 段读到时直接忽略。
    /// <summary>Worker（拆分出来的子智能体）用的模型。默认跟主模型。</summary>
    public ModelBinding Worker { get; set; } = new();

    /// <summary>一套「接口地址 + Key + 模型名 + 协议」的绑定，可单独给 Worker 用。</summary>
    public sealed class ModelBinding
    {
        /// <summary>true = 跟随主模型（用 ApiUrl/ApiKey/ApiModel/ApiFormat）。</summary>
        public bool UseMain { get; set; } = true;
        public string ApiUrl { get; set; } = "";
        public string ApiKey { get; set; } = "";
        public string ApiModel { get; set; } = "";
        public string ApiFormat { get; set; } = "openai";

        [JsonIgnore]
        public bool Configured => !UseMain && ApiModel.Trim().Length > 0;

        // 地址 / 协议 / Key 留空 = 沿用主接口：同一个网关只换个模型是最常见的用法，没必要让用户重抄三遍
        public bool HasOwnEndpoint => !UseMain && ApiUrl.Trim().Length > 0;

        public ModelBinding Clone() => new()
        {
            UseMain = UseMain, ApiUrl = ApiUrl, ApiKey = ApiKey, ApiModel = ApiModel, ApiFormat = ApiFormat,
        };
    }

    /// <summary>Blender 可执行文件路径（连接器连接时写回；留空则自动探测）。</summary>
    public string BlenderPath { get; set; } = "";

    /// <summary>运行时包目录（安装包之外单独下的 ffmpeg / Blender）。留空 = 用 &lt;data&gt;/runtime。</summary>
    public string RuntimeDir { get; set; } = "";

/// <summary>GitHub 设备码登录用的 client_id，留空用内置 App。</summary>
    public string GitHubClientId { get; set; } = "";

    /// <summary>SuperAgent：用户消息是否先交 Router 判定再决定直做还是拆 Worker（默认开）。</summary>
    public bool RouterAuto { get; set; } = true;

    /// <summary>SuperAgent Watchdog：Worker/Router 会话多久没动静算卡死（分钟，默认 10）。</summary>
    public int WatchdogMinutes { get; set; } = 10;

    /// <summary>桌宠左上角坐标（拖到哪记到哪）；-1 表示用默认的右下角位置。</summary>
    /// <summary>WebView2 兼容模式：界面渲染进程崩溃过就记住，下次直接用兼容参数启动。</summary>
    public bool WebCompat { get; set; } = false;

    public int PetX { get; set; } = -1;
    public int PetY { get; set; } = -1;

    /// <summary>按供应商保存的 API 配置档案：key = 该供应商的「API 地址」。 用来解决「换了供应商就得把地址/模型/Key 全部重填一遍，想换回去又忘了上次填的啥」。</summary>
    public Dictionary<string, ApiProfile> ApiProfiles { get; set; } = new();

    /// <summary>本机 AI 程序列表：把豆包 CLI / Claude Code / 自写脚本接进来当"背后的对话者"。</summary>
    public List<LocalAgentCfg> LocalAgents { get; set; } = new();

    /// <summary>
    /// 豆包网关：把本机豆包 CLI 包装成 OpenAI 兼容的本地 HTTP 端点，
    /// 让 DeepSleep（及任何支持自定义 API 地址的工具）直接借豆包登录态对话。
    /// </summary>
    public DoubaoGatewayCfg DoubaoGateway { get; set; } = new();

    // ---- 混合 Agent ------------------------------------------------------
    // 一套档案配齐对话 / 看图 / 画图 / 生视频 / 听音频 / 看视频 / 语音生成七个模型，共用一个会话历史。
    // 注意：内置的「默认」Agent 不在这个列表里（它是虚拟的，随网关令牌生成），
    // 列表里只存用户自己配的那些，避免升级时把内置那条写进配置文件。
    public List<HybridAgent> HybridAgents { get; set; } = new();

    /// <summary>当前选中的混合 Agent id（空 = 没在用混合 Agent，还是老的单模型模式）。</summary>
    public string ActiveHybrid { get; set; } = "";

    /// <summary>官方网关按账号签发的访问令牌（内置「默认」Agent 用它，不是上游 Key）。</summary>
    public string GatewayToken { get; set; } = "";

    /// <summary>官方网关绑定的账号标识（微信 openid / 设备号），只用于界面显示。</summary>
    public string GatewayAccount { get; set; } = "";

    // ---- DeepSeek 官方账号（不是 DeepSleep 网关，是 platform.deepseek.com 那个账号）----
    // 登录一次就拿账号额度，不必填 API Key：推理请求带 x-dsh-auth-token 打到
    // api.deepseek.com/anthropic。token 属于密钥，由 IsSecretName 统一 DPAPI 加密。
    public string DsAccountToken { get; set; } = "";
    public string DsAccountName { get; set; } = "";
    public string DsAccountId { get; set; } = "";
    public string DsAccountAvatar { get; set; } = "";
    public string DsAccountBalance { get; set; } = "";
    public string DsAccountBonus { get; set; } = "";

    /// <summary>最后一次成功同步设置的时间（ISO 8601，云端给的时间戳），仅用于界面显示「上次同步」。</summary>
    public string SyncAt { get; set; } = "";

    /// <summary>
    /// 云端同步用的盐（base64，公开值）。它和密文一起上传、一起下发 ——
    /// 盐公开不影响安全，没有密码照样解不开；换台电脑要靠它派生同一把同步密钥。
    /// </summary>
    public string SyncSalt { get; set; } = "";

    /// <summary>
    /// 当前令牌是不是「登录账号」的（false = 匿名设备令牌）。
    /// 设备令牌每台机器都不一样，拿它去同步设置没有意义，所以同步功能只认登录态。
    /// </summary>
    public bool GatewayLoggedIn { get; set; } = false;

    /// <summary>音频识别（chat/completions 的 input_audio）。</summary>
    public string AudioApiUrl { get; set; } = "";
    public string AudioApiKey { get; set; } = "";
    public string AudioModel { get; set; } = "";

    // ---- 语音（TTS 输出 / ASR 输入）--------------------------------------
    /// <summary>语音识别接口（DeepSeek：https://api.deepseek.com/v1/tools/asr；OpenAI 兼容：/audio/transcriptions）。</summary>
    public string AsrApiUrl { get; set; } = "";
    public string AsrApiKey { get; set; } = "";
    public string AsrModel { get; set; } = "";

    /// <summary>语音合成接口（DeepSeek：/v1/tools/tts 返回裸 PCM；别家：/audio/speech）。</summary>
    public string TtsApiUrl { get; set; } = "";
    public string TtsApiKey { get; set; } = "";
    /// <summary>音色/模型：DeepSeek 是 stella（女声）/ tide（男声）。留空 = 不会合成语音。</summary>
    public string TtsModel { get; set; } = "";
    /// <summary>静音：完全不合成（连流式边念也停），顶栏喇叭一键切换。</summary>
    public bool VoiceMuted { get; set; } = false;
    /// <summary>流式朗读：正文一边流出来一边送去合成（关掉就只在整轮结束后整段合成）。</summary>
    public bool VoiceAuto { get; set; } = true;
    /// <summary>
    /// 「打电话」模式：麦克风输入 → 识别 → 回答 → 朗读，循环。
    ///
    /// 这是**会话态**，不落盘：以前它会跟着配置存下来，于是「通话中关掉程序」之后再启动，
    /// 用户明明关了流式朗读，引擎却因为残留的 VoiceCall=true 偷偷开始合成 —— 花钱且莫名。
    /// 通话只能由界面当次开启，重启即视为挂断。
    /// </summary>
    [JsonIgnore]
    public bool VoiceCall { get; set; } = false;
    /// <summary>视频识别（video_url；不支持时降级成抽帧 + 看图模型）。</summary>
    public string VideoUnderstandApiUrl { get; set; } = "";
    public string VideoUnderstandApiKey { get; set; } = "";
    public string VideoUnderstandModel { get; set; } = "";

    /// <summary>单个供应商的配置快照。</summary>
    public sealed class ApiProfile
    {
        public string ApiKey { get; set; } = "";
        public string ApiModel { get; set; } = "";
        public string ApiFormat { get; set; } = "openai";
        /// <summary>界面下拉里显示的供应商名（方便以后在列表里认出来）。</summary>
        public string Label { get; set; } = "";
        /// <summary>最后一次使用时间（ISO 8601），用于「最近使用」排序。</summary>
        public string Updated { get; set; } = "";
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private string _path = "";

    [JsonIgnore]
    public string ConfigPath => _path;

    /// <summary>
    /// 读到过明文密钥（老版本写下的配置）。启动后要立刻 <see cref="Save"/> 一次把它们封存掉，
    /// 不然明文会一直留在磁盘上。
    /// </summary>
    [JsonIgnore]
    public bool HadPlaintextSecrets { get; private set; }

    /// <summary>有密钥解不开：配置文件来自别的电脑 / 别的 Windows 账户，只能重新填。</summary>
    [JsonIgnore]
    public bool KeyUnreadable { get; private set; }

    /// <summary>
    /// 哪些字段算密钥。判据故意宽一点（任何以 apikey 结尾的、网关令牌、槽位的 key），
    /// 以后加新供应商不会因为忘了登记就漏成明文。
    /// </summary>
    private static bool IsSecretName(string name)
    {
        string n = name.ToLowerInvariant();
        return n.EndsWith("apikey", StringComparison.Ordinal)
               || n == "gatewaytoken"
               || n == "dsaccounttoken"
               || n == "key";
    }

    /// <summary>拿一份「接口指向某绑定」的配置副本：Router / Worker 各自指定模型时用。</summary>
    /// <summary>
    /// 把一份「角色绑定」（Worker）叠到基准配置上。
    /// <paramref name="inherit"/> 是基准：混合 Agent 生效时传混合 Agent 的配置，
    /// 这样「只填了模型名」的角色会继承混合 Agent 的地址与 Key，而不是掉回旧的主接口。
    /// 没配（UseMain 或模型为空）就直接返回基准，调用方不用自己判空。
    /// </summary>
    public AppConfig WithBinding(ModelBinding? b, AppConfig? inherit = null)
    {
        var baseCfg = inherit ?? this;
        if (b == null || !b.Configured) return baseCfg;
        var c = (AppConfig)baseCfg.MemberwiseClone();
        c.ApiModel = b.ApiModel.Trim();
        // 自带了地址才用它的协议；沿用基准接口时协议也跟着基准走，免得「换了协议却说用主地址」
        if (b.HasOwnEndpoint)
        {
            c.ApiUrl = b.ApiUrl.Trim();
            if (!string.IsNullOrWhiteSpace(b.ApiFormat)) c.ApiFormat = b.ApiFormat.Trim();
        }
        // Key 留空就沿用基准的 Key：同一个网关换了模型名，没必要再抄一遍 Key
        c.ApiKey = string.IsNullOrWhiteSpace(b.ApiKey) ? baseCfg.ApiKey : b.ApiKey.Trim();
        return c;
    }

    /// <summary>
    /// 拿一份「六个槽位都指向某个混合 Agent」的配置副本。
    ///
    /// 这是混合 Agent 的全部实现：不改 Agent 主循环，只把地址 / Key / 模型换掉。
    /// 因此主模型、看图、画图、听音频本来就在同一条会话历史里 —— 上下文共享是免费的，
    /// 而不是靠「把上一步的输出手抄给下一步」。
    /// </summary>
    public AppConfig WithHybrid(HybridAgent? h)
    {
        // 绑了供应商的档案：地址 / Key / 协议换成那家供应商档案里的实际值
        h = ResolveHybrid(h);
        if (h == null || !h.Configured) return this;
        var c = (AppConfig)MemberwiseClone();
        string key = (h.ApiKey ?? "").Trim();

        // 每个槽位都可能自己带「地址 + Key」（高级选项里填的）；留空就沿用 Agent 级的。
        // 这样同一份档案里，对话走网关、画图走别家、看视频再走第三家，都能配得下。
        string chat = h.UrlOf(h.ChatAdv, HybridAgent.TailChatOf);
        string chatKey = h.KeyOf(h.ChatAdv);

        c.ApiUrl = chat;
        c.ApiKey = chatKey;
        c.ApiModel = h.ChatModel.Trim();
        if (!string.IsNullOrWhiteSpace(h.ChatAdv?.Format)) c.ApiFormat = h.ChatAdv.Format.Trim();
        else if (!string.IsNullOrWhiteSpace(h.ApiFormat)) c.ApiFormat = h.ApiFormat.Trim();
        // 档案自己写了请求体就用它的，留空沿用全局的那份
        if (!string.IsNullOrWhiteSpace(h.ExtraBody)) c.ExtraBody = h.ExtraBody;

        // 主模型能吃图就直接内联图片：少一次转发，也少一次「图片描述失真」
        c.MultimodalMain = true;

        // 没单独指定看图模型 = 主模型自己看
        bool ownVision = !string.IsNullOrWhiteSpace(h.VisionModel);
        c.VisionApiUrl = h.UrlOf(h.VisionAdv, HybridAgent.TailChatOf);
        c.VisionApiKey = h.KeyOf(h.VisionAdv);
        c.VisionModel = ownVision ? h.VisionModel.Trim() : h.ChatModel.Trim();

        c.ImageApiUrl = h.UrlOf(h.ImageAdv, HybridAgent.TailImageOf);
        c.ImageApiKey = h.KeyOf(h.ImageAdv);
        c.ImageModel = h.ImageModel.Trim();

        // 视频生成留空 = 这个 Agent 不提供这项能力（工具会直接说明，而不是发个空模型名出去）
        c.VideoApiUrl = h.UrlOf(h.VideoAdv, HybridAgent.TailVideoOf);
        c.VideoApiKey = h.KeyOf(h.VideoAdv);
        c.VideoModel = h.VideoModel.Trim();
        c.VideoPollUrl = "";   // 交给 VideoGenClient 按协议推导

        c.AudioApiUrl = h.UrlOf(h.AudioAdv, HybridAgent.TailChatOf);
        c.AudioApiKey = h.KeyOf(h.AudioAdv);
        c.AudioModel = h.AudioModel.Trim();

        // 语音输出：地址按 Agent 的根地址推（DeepSeek 认 /tools/tts，别家认 /audio/speech），
        // 槽位高级选项里填了独立地址就直接用它 —— 常见搭配是「对话走网关、配音走自家 TTS」。
        c.TtsApiUrl = h.TtsUrlOf();
        c.TtsApiKey = h.KeyOf(h.TtsAdv);
        c.TtsModel = h.TtsModel.Trim();

        c.VideoUnderstandApiUrl = h.UrlOf(h.VideoUnderstandAdv, HybridAgent.TailChatOf);
        c.VideoUnderstandApiKey = h.KeyOf(h.VideoUnderstandAdv);
        c.VideoUnderstandModel = h.VideoUnderstandModel.Trim();

        // 混了别家的 Key 就别再往智谱的免费 Key 上回落了 —— 会把请求发错门
        if (key.Length > 0 || chatKey.Length > 0 || h.AdvCount > 0) c.UseFreeKey = false;

        c.ActiveHybrid = h.Id;
        return c;
    }

    /// <summary>
    /// 绑了供应商（3.1.0 的供应商档案）的混合 Agent：把地址 / Key / 协议换成那家档案里的实际值。
    /// 每次生效时现取，所以供应商换了 Key、改了模型，混合 Agent 下次请求就跟上，不用重新保存。
    /// </summary>
    public HybridAgent? ResolveHybrid(HybridAgent? h)
    {
        if (h == null || string.IsNullOrWhiteSpace(h.ProviderUrl)) return h;
        string url = h.ProviderUrl.Trim();
        if (!ApiProfiles.TryGetValue(url, out var p) || p == null) return h;
        return h.WithProvider(url, p.ApiKey, p.ApiFormat);
    }

    /// <summary>
    /// 按 id 找混合 Agent（只查用户自己配的那些）。
    /// 内置「默认」已下线：它花的是官方网关的钱，不该再被自动选中或当成兜底。
    /// 老配置里残留的 <c>deepseek-default</c> 一律当作「没有选中」处理，由调用方清掉。
    /// </summary>
    public HybridAgent? HybridById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (HybridDefaults.IsDefaultId(id)) return null;
        return HybridAgents.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>当前生效的混合 Agent（没选或找不到返回 null）。</summary>
    public HybridAgent? ActiveHybridAgent => HybridById(ActiveHybrid);

    /// <summary>界面/取消时用：切成单模型模式。</summary>
    public void ClearHybrid() => ActiveHybrid = "";

    public static AppConfig Load(string dir)
    {
        var cfg = new AppConfig();
        cfg._path = Path.Combine(dir, "config.json");
        try
        {
            // 万一配置被升级程序弄丢了（以前踩过：安装包里的空模板把用户的配置覆盖掉），
            // 用升级前自动留的 config.json.bak 恢复，别让人重填一次 API Key
            if (!File.Exists(cfg._path) && File.Exists(cfg._path + ".bak"))
            {
                try { File.Copy(cfg._path + ".bak", cfg._path, true); } catch { }
            }
            SecretBox.Configure(dir);
            if (File.Exists(cfg._path))
            {
                string json = File.ReadAllText(cfg._path);

                // 密钥在磁盘上是密文。这里先整体解封：解出来的明文只活在这个对象里，
                // 下次 Save 会重新封上。老版本留下的明文也走这条路（记为「需要迁移」）。
                json = UnsealDocument(json, cfg);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                // 兼容旧字段名 deepseek_api_key（历史版本）与新字段 ApiKey
                string? v;
                if ((v = GetStr(root, "apiKey", "ApiKey", "deepseek_api_key")) != null) cfg.ApiKey = v;
                if ((v = GetStr(root, "apiFormat", "ApiFormat")) != null) cfg.ApiFormat = v;
                if ((v = GetStr(root, "extraBody", "ExtraBody")) != null) cfg.ExtraBody = v;
                if ((v = GetStr(root, "apiUrl", "ApiUrl")) != null) cfg.ApiUrl = v;
                if ((v = GetStr(root, "apiModel", "ApiModel")) != null) cfg.ApiModel = v;
                if ((root.TryGetProperty("apiThinking", out var at) || root.TryGetProperty("ApiThinking", out at)))
                    cfg.ApiThinking = at.ValueKind == JsonValueKind.True;
                if ((v = GetStr(root, "reasoningEffort", "ReasoningEffort")) != null) cfg.ReasoningEffort = v;
                // 空值不覆盖默认更新源（老配置里可能是 "UpdateUrl": ""，会把默认值写没）
                if ((v = GetStr(root, "updateUrl", "UpdateUrl")) != null && v.Trim().Length > 0) cfg.UpdateUrl = v;
                if ((root.TryGetProperty("autoCheckUpdate", out var acu) || root.TryGetProperty("AutoCheckUpdate", out acu)))
                    cfg.AutoCheckUpdate = acu.ValueKind != JsonValueKind.False;
                if ((v = GetStr(root, "ollamaModel", "OllamaModel")) != null) cfg.OllamaModel = v;
                if ((v = GetStr(root, "ollamaModelStrong", "OllamaModelStrong")) != null) cfg.OllamaModelStrong = v;
                if ((v = GetStr(root, "ollamaUrl", "OllamaUrl")) != null) cfg.OllamaUrl = v;
                if ((v = GetStr(root, "imageApiUrl", "ImageApiUrl")) != null) cfg.ImageApiUrl = v;
                if ((v = GetStr(root, "imageApiKey", "ImageApiKey")) != null) cfg.ImageApiKey = v;
                if ((v = GetStr(root, "imageModel", "ImageModel")) != null) cfg.ImageModel = v;
                if ((v = GetStr(root, "visionApiUrl", "VisionApiUrl")) != null) cfg.VisionApiUrl = v;
                if ((v = GetStr(root, "visionApiKey", "VisionApiKey")) != null) cfg.VisionApiKey = v;
                if ((v = GetStr(root, "visionModel", "VisionModel")) != null) cfg.VisionModel = v;
                if ((v = GetStr(root, "videoApiUrl", "VideoApiUrl")) != null) cfg.VideoApiUrl = v;
                if ((v = GetStr(root, "videoPollUrl", "VideoPollUrl")) != null) cfg.VideoPollUrl = v;
                if ((v = GetStr(root, "videoApiKey", "VideoApiKey")) != null) cfg.VideoApiKey = v;
                if ((v = GetStr(root, "videoModel", "VideoModel")) != null) cfg.VideoModel = v;
                if (root.TryGetProperty("useFreeKey", out var ufk) &&
                    (ufk.ValueKind == JsonValueKind.True || ufk.ValueKind == JsonValueKind.False))
                    cfg.UseFreeKey = ufk.GetBoolean();
                if ((root.TryGetProperty("multimodalMain", out var mm) || root.TryGetProperty("MultimodalMain", out mm)) &&
                    (mm.ValueKind == JsonValueKind.True || mm.ValueKind == JsonValueKind.False))
                    cfg.MultimodalMain = mm.GetBoolean();
                if ((v = GetStr(root, "counterApiUrl", "CounterApiUrl")) != null) cfg.CounterApiUrl = v;
                if ((v = GetStr(root, "counterApiKey", "CounterApiKey")) != null) cfg.CounterApiKey = v;
                if ((v = GetStr(root, "counterModel", "CounterModel")) != null) cfg.CounterModel = v;
                if (root.TryGetProperty("useOllama", out var uo) || root.TryGetProperty("UseOllama", out uo))
                    if (uo.ValueKind == JsonValueKind.True || uo.ValueKind == JsonValueKind.False)
                        cfg.UseOllama = uo.GetBoolean();
                // 下面几项早先只有写、没有读：隐藏了桌宠 / 选了线路，重启就白设了
                if (root.TryGetProperty("petEnabled", out var pe) || root.TryGetProperty("PetEnabled", out pe))
                    if (pe.ValueKind == JsonValueKind.True || pe.ValueKind == JsonValueKind.False)
                        cfg.PetEnabled = pe.GetBoolean();
                if (root.TryGetProperty("webSearch", out var ws) || root.TryGetProperty("WebSearch", out ws))
                    if (ws.ValueKind == JsonValueKind.True || ws.ValueKind == JsonValueKind.False)
                        cfg.WebSearch = ws.GetBoolean();
                // webCompat 以前只有写、没有读：WebView2 渲染进程崩过一次后虽然记下了「下次用兼容参数」，
                // 但重启时这个字段又被默认值 false 盖掉，于是每次启动都再崩一次、兜底永远不生效。
                if (root.TryGetProperty("webCompat", out var wc) || root.TryGetProperty("WebCompat", out wc))
                    if (wc.ValueKind == JsonValueKind.True || wc.ValueKind == JsonValueKind.False)
                        cfg.WebCompat = wc.GetBoolean();
                // DeepSeek 官方账号：token 由 UnsealDocument 统一解成明文，这里必须读回来，
                // 否则「登录成功 → 重启 → 又变成未登录」，余额和账号额度全用不了。
                if ((v = GetStr(root, "dsAccountToken", "DsAccountToken")) != null) cfg.DsAccountToken = v.Trim();
                if ((v = GetStr(root, "dsAccountName", "DsAccountName")) != null) cfg.DsAccountName = v.Trim();
                if ((v = GetStr(root, "dsAccountId", "DsAccountId")) != null) cfg.DsAccountId = v.Trim();
                if ((v = GetStr(root, "dsAccountAvatar", "DsAccountAvatar")) != null) cfg.DsAccountAvatar = v.Trim();
                if ((v = GetStr(root, "dsAccountBalance", "DsAccountBalance")) != null) cfg.DsAccountBalance = v.Trim();
                if ((v = GetStr(root, "dsAccountBonus", "DsAccountBonus")) != null) cfg.DsAccountBonus = v.Trim();
                if ((v = GetStr(root, "updateSource", "UpdateSource")) != null)
                    cfg.UpdateSource = v.Trim().ToLowerInvariant() == "github" ? "github" : "gitee";
                // 兼容旧版本配置里的布尔开关：giteeMirror=true 就是 Gitee 线路，false 是 GitHub 线路
                else if (root.TryGetProperty("giteeMirror", out var gm) || root.TryGetProperty("GiteeMirror", out gm))
                    if (gm.ValueKind == JsonValueKind.True || gm.ValueKind == JsonValueKind.False)
                        cfg.UpdateSource = gm.GetBoolean() ? "gitee" : "github";
                if (root.TryGetProperty("petX", out var px) || root.TryGetProperty("PetX", out px))
                    if (px.ValueKind == JsonValueKind.Number && px.TryGetInt32(out int pxv)) cfg.PetX = pxv;
                if ((v = GetStr(root, "blenderPath", "BlenderPath")) != null) cfg.BlenderPath = v;
                if ((v = GetStr(root, "runtimeDir", "RuntimeDir")) != null) cfg.RuntimeDir = v;
                if ((v = GetStr(root, "githubClientId", "GitHubClientId")) != null) cfg.GitHubClientId = v;
                if (root.TryGetProperty("routerAuto", out var ra) || root.TryGetProperty("RouterAuto", out ra))
                    if (ra.ValueKind == JsonValueKind.True || ra.ValueKind == JsonValueKind.False) cfg.RouterAuto = ra.GetBoolean();
                if (root.TryGetProperty("watchdogMinutes", out var wd) || root.TryGetProperty("WatchdogMinutes", out wd))
                    if (wd.ValueKind == JsonValueKind.Number && wd.TryGetInt32(out int wdv) && wdv >= 0)
                        cfg.WatchdogMinutes = Math.Clamp(wdv, 0, 240);
                // 上下文上限以前只存不读：用户手填的值重启就没了，用量环又回到模型推断值。
                if (root.TryGetProperty("ctxWindowOverride", out var cwo) || root.TryGetProperty("CtxWindowOverride", out cwo))
                    if (cwo.ValueKind == JsonValueKind.Number && cwo.TryGetInt32(out int cwv)) cfg.CtxWindowOverride = cwv;
                if (root.TryGetProperty("petY", out var py) || root.TryGetProperty("PetY", out py))
                    if (py.ValueKind == JsonValueKind.Number && py.TryGetInt32(out int pyv)) cfg.PetY = pyv;
                // Router 没有独立绑定（主对话就是 Router）；老配置里的 "router" 段直接忽略。
                // Worker 的独立模型绑定（嵌套对象；旧配置没有这段就保持「跟随主模型」）
                if (root.TryGetProperty("worker", out var wk) || root.TryGetProperty("Worker", out wk))
                    cfg.Worker = ReadBinding(wk) ?? cfg.Worker;
                // 供应商档案：以前只写不读 —— 存了一堆供应商，重启全没了。
                if (root.TryGetProperty("apiProfiles", out var aps) || root.TryGetProperty("ApiProfiles", out aps))
                {
                    if (aps.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var kv in aps.EnumerateObject())
                        {
                            if (kv.Value.ValueKind != JsonValueKind.Object) continue;
                            var one = kv.Value;
                            cfg.ApiProfiles[kv.Name] = new ApiProfile
                            {
                                ApiKey = GetStr(one, "apiKey", "ApiKey") ?? "",
                                ApiModel = GetStr(one, "apiModel", "ApiModel") ?? "",
                                ApiFormat = GetStr(one, "apiFormat", "ApiFormat") ?? "openai",
                                Label = GetStr(one, "label", "Label") ?? "",
                                Updated = GetStr(one, "updated", "Updated") ?? "",
                            };
                        }
                    }
                }
                // 本机 AI 程序列表（豆包 CLI 等）：给模型当"背后的对话者"用
                if (root.TryGetProperty("localAgents", out var las) || root.TryGetProperty("LocalAgents", out las))
                {
                    if (las.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var one in las.EnumerateArray())
                        {
                            if (one.ValueKind != JsonValueKind.Object) continue;
                            var c = new LocalAgentCfg
                            {
                                Id = GetStr(one, "id", "Id") ?? "",
                                Name = GetStr(one, "name", "Name") ?? "",
                                Command = GetStr(one, "command", "Command") ?? "",
                                Args = GetStr(one, "args", "Args") ?? "{prompt}",
                                WorkDir = GetStr(one, "workDir", "WorkDir") ?? "",
                                Hint = GetStr(one, "hint", "Hint") ?? "",
                            };
                            if (one.TryGetProperty("timeoutSec", out var ts) || one.TryGetProperty("TimeoutSec", out ts))
                                if (ts.ValueKind == JsonValueKind.Number && ts.TryGetInt32(out int tsv)) c.TimeoutSec = tsv;
                            if (one.TryGetProperty("useShell", out var ush) || one.TryGetProperty("UseShell", out ush))
                                c.UseShell = ush.ValueKind == JsonValueKind.True;
                            if (one.TryGetProperty("enabled", out var ena) || one.TryGetProperty("Enabled", out ena))
                                c.Enabled = ena.ValueKind != JsonValueKind.False;
                            if (c.Command.Trim().Length > 0) cfg.LocalAgents.Add(c);
                        }
                    }
                }
                // 混合 Agent：列表 + 当前选中 + 网关令牌
                if (root.TryGetProperty("hybridAgents", out var has) || root.TryGetProperty("HybridAgents", out has))
                {
                    if (has.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var one in has.EnumerateArray())
                        {
                            var h = ReadHybrid(one);
                            if (h != null && h.Id.Trim().Length > 0) cfg.HybridAgents.Add(h);
                        }
                    }
                }
                if ((v = GetStr(root, "activeHybrid", "ActiveHybrid")) != null) cfg.ActiveHybrid = v;
                if ((v = GetStr(root, "gatewayToken", "GatewayToken")) != null) cfg.GatewayToken = v;
                if ((v = GetStr(root, "gatewayAccount", "GatewayAccount")) != null) cfg.GatewayAccount = v;
                if ((v = GetStr(root, "syncAt", "SyncAt")) != null) cfg.SyncAt = v;
                if ((v = GetStr(root, "syncSalt", "SyncSalt")) != null) cfg.SyncSalt = v;
                if ((root.TryGetProperty("gatewayLoggedIn", out var gli) || root.TryGetProperty("GatewayLoggedIn", out gli)))
                    if (gli.ValueKind == System.Text.Json.JsonValueKind.True || gli.ValueKind == System.Text.Json.JsonValueKind.False)
                        cfg.GatewayLoggedIn = gli.GetBoolean();
                if ((v = GetStr(root, "audioApiUrl", "AudioApiUrl")) != null) cfg.AudioApiUrl = v;
                if ((v = GetStr(root, "audioApiKey", "AudioApiKey")) != null) cfg.AudioApiKey = v;
                if ((v = GetStr(root, "audioModel", "AudioModel")) != null) cfg.AudioModel = v;
                if ((v = GetStr(root, "asrApiUrl", "AsrApiUrl")) != null) cfg.AsrApiUrl = v;
                if ((v = GetStr(root, "asrApiKey", "AsrApiKey")) != null) cfg.AsrApiKey = v;
                if ((v = GetStr(root, "asrModel", "AsrModel")) != null) cfg.AsrModel = v;
                if ((v = GetStr(root, "ttsApiUrl", "TtsApiUrl")) != null) cfg.TtsApiUrl = v;
                if ((v = GetStr(root, "ttsApiKey", "TtsApiKey")) != null) cfg.TtsApiKey = v;
                if ((v = GetStr(root, "ttsModel", "TtsModel")) != null) cfg.TtsModel = v;
                if ((root.TryGetProperty("voiceMuted", out var vm) || root.TryGetProperty("VoiceMuted", out vm)))
                    if (vm.ValueKind == System.Text.Json.JsonValueKind.True || vm.ValueKind == System.Text.Json.JsonValueKind.False)
                        cfg.VoiceMuted = vm.GetBoolean();
                if ((root.TryGetProperty("voiceAuto", out var va) || root.TryGetProperty("VoiceAuto", out va)))
                    if (va.ValueKind == System.Text.Json.JsonValueKind.True || va.ValueKind == System.Text.Json.JsonValueKind.False)
                        cfg.VoiceAuto = va.GetBoolean();
                // voiceCall 是通话中的临时状态，故意不读回来（见 VoiceCall 的说明）：
                // 旧配置里可能留着 true，读进来就会变成「一启动就自己念」。
                if ((v = GetStr(root, "videoUnderstandApiUrl", "VideoUnderstandApiUrl")) != null) cfg.VideoUnderstandApiUrl = v;
                if ((v = GetStr(root, "videoUnderstandApiKey", "VideoUnderstandApiKey")) != null) cfg.VideoUnderstandApiKey = v;
                if ((v = GetStr(root, "videoUnderstandModel", "VideoUnderstandModel")) != null) cfg.VideoUnderstandModel = v;
            }
        }
        catch
        {
            // 配置损坏时用默认值
        }
        return cfg;
    }

    /// <summary>读一个 {useMain, apiUrl, apiKey, apiModel, apiFormat} 绑定；类型不对就返回 null。</summary>
    public static ModelBinding? ReadBinding(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var b = new ModelBinding();
        if (el.TryGetProperty("useMain", out var um) || el.TryGetProperty("UseMain", out um))
            if (um.ValueKind == JsonValueKind.True || um.ValueKind == JsonValueKind.False) b.UseMain = um.GetBoolean();
        b.ApiUrl = GetStr(el, "apiUrl", "ApiUrl") ?? "";
        b.ApiKey = GetStr(el, "apiKey", "ApiKey") ?? "";
        b.ApiModel = GetStr(el, "apiModel", "ApiModel") ?? "";
        b.ApiFormat = GetStr(el, "apiFormat", "ApiFormat") ?? "openai";
        return b;
    }

    /// <summary>读一个混合 Agent 对象；类型不对返回 null。</summary>
    public static HybridAgent? ReadHybrid(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        return new HybridAgent
        {
            Id = GetStr(el, "id", "Id") ?? "",
            Name = GetStr(el, "name", "Name") ?? "",
            ApiUrl = GetStr(el, "apiUrl", "ApiUrl") ?? "",
            ApiKey = GetStr(el, "apiKey", "ApiKey") ?? "",
            ApiFormat = GetStr(el, "apiFormat", "ApiFormat") ?? "openai",
            ExtraBody = GetStr(el, "extraBody", "ExtraBody") ?? "",
            ProviderUrl = GetStr(el, "providerUrl", "ProviderUrl") ?? "",
            ChatModel = GetStr(el, "chatModel", "ChatModel") ?? "",
            VisionModel = GetStr(el, "visionModel", "VisionModel") ?? "",
            ImageModel = GetStr(el, "imageModel", "ImageModel") ?? "",
            VideoModel = GetStr(el, "videoModel", "VideoModel") ?? "",
            AudioModel = GetStr(el, "audioModel", "AudioModel") ?? "",
            TtsModel = GetStr(el, "ttsModel", "TtsModel") ?? "",
            VideoUnderstandModel = GetStr(el, "videoUnderstandModel", "VideoUnderstandModel") ?? "",
            WorkerModel = GetStr(el, "workerModel", "WorkerModel") ?? "",
            ChatAdv = ReadSlotApiAny(el, "chatModel", "ChatAdv"),
            VisionAdv = ReadSlotApiAny(el, "visionModel", "VisionAdv"),
            ImageAdv = ReadSlotApiAny(el, "imageModel", "ImageAdv"),
            VideoAdv = ReadSlotApiAny(el, "videoModel", "VideoAdv"),
            AudioAdv = ReadSlotApiAny(el, "audioModel", "AudioAdv"),
            TtsAdv = ReadSlotApiAny(el, "ttsModel", "TtsAdv"),
            VideoUnderstandAdv = ReadSlotApiAny(el, "videoUnderstandModel", "VideoUnderstandAdv"),
            WorkerAdv = ReadSlotApiAny(el, "workerModel", "WorkerAdv"),
            BuiltIn = (el.TryGetProperty("builtIn", out var bi) || el.TryGetProperty("BuiltIn", out bi)) &&
                      bi.ValueKind == JsonValueKind.True,
            Updated = GetStr(el, "updated", "Updated") ?? "",
        };
    }

    /// <summary>
    /// 读槽位高级选项，两种落盘形态都认：
    /// 嵌套的 <c>adv:{"imageModel":{…}}</c>（前端提交、手写配置的样子），
    /// 以及序列化时的独立属性 <c>ImageAdv:{…}</c>（程序自己保存出来的样子）。
    /// 只认一种的话，界面上填的独立接口保存后就再也读不回来。
    /// </summary>
    public static HybridAgent.HybridSlotApi ReadSlotApiAny(JsonElement el, string slotKey, string propName)
    {
        var api = ReadSlotApi(el, slotKey);
        if (api.Any) return api;

        string camel = char.ToLowerInvariant(propName[0]) + propName[1..];
        if (!el.TryGetProperty(propName, out var s) && !el.TryGetProperty(camel, out s)) return api;
        if (s.ValueKind != JsonValueKind.Object) return api;

        api.Url = (GetStr(s, "url", "Url") ?? "").Trim();
        api.Key = (GetStr(s, "key", "Key") ?? "").Trim();
        api.Format = (GetStr(s, "format", "Format") ?? "").Trim();
        return api;
    }

    /// <summary>读某个槽位的高级选项：{"adv":{"chatModel":{"url":…,"key":…,"format":…}}}。</summary>
    public static HybridAgent.HybridSlotApi ReadSlotApi(JsonElement el, string slotKey)
    {
        var api = new HybridAgent.HybridSlotApi();
        if (!el.TryGetProperty("adv", out var adv) && !el.TryGetProperty("Adv", out adv)) return api;
        if (adv.ValueKind != JsonValueKind.Object) return api;
        // 落盘时属性名是 PascalCase（ImageModel），手写配置里是 camelCase（imageModel）
        string pascal = char.ToUpperInvariant(slotKey[0]) + slotKey[1..];
        if (!adv.TryGetProperty(slotKey, out var s) && !adv.TryGetProperty(pascal, out s)) return api;
        if (s.ValueKind != JsonValueKind.Object) return api;
        api.Url = (GetStr(s, "url", "Url") ?? "").Trim();
        api.Key = (GetStr(s, "key", "Key") ?? "").Trim();
        api.Format = (GetStr(s, "format", "Format") ?? "").Trim();
        api.Clear = (s.TryGetProperty("clear", out var clr) || s.TryGetProperty("Clear", out clr)) &&
                    clr.ValueKind == JsonValueKind.True;
        return api;
    }

    /// <summary>按候选字段名查找字符串，找不到返回 null（保留调用方默认值）。</summary>
    private static string? GetStr(JsonElement root, params string[] names)
    {
        foreach (var n in names)
        {
            if (root.TryGetProperty(n, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
        }
        return null;
    }

    /// <summary>
    /// 生成要同步到云端的那份设置。
    ///
    /// 剔除五类东西：
    /// - 所有 API Key / 令牌：密钥不出这台机器。服务器上存的既不是明文，也不是它解得开的密文；
    ///   换电脑后 Key 需要重填，其它设置照常跟过来；
    /// - GatewayToken / GatewayAccount：这是「这台设备」的登录令牌，同步过去会把另一台
    ///   机器顶成同一个身份，还可能让新机器拿着旧机器的令牌；
    /// - SyncAt：本机的同步记录，不是设置；
    /// - PetX / PetY：桌宠的屏幕坐标，换一台分辨率不同的电脑只会跑到屏幕外。
    /// </summary>
    public string ToSyncJson()
    {
        var node = JsonSerializer.SerializeToNode(this, JsonOpts) as JsonObject ?? new JsonObject();
        foreach (var k in new[] { "GatewayToken", "GatewayAccount", "SyncAt", "PetX", "PetY" })
            node.Remove(k);

        // 密钥一个都不上传：服务器上既没有明文，也没有「服务器能解开的密文」。
        // 换电脑时密钥要重填，这是刻意的取舍 —— 见 CarrySecretsTo 的说明。
        StripSecrets(node);
        return node.ToJsonString();
    }

    /// <summary>
    /// 从云端下发的 JSON 还原一份配置（不写本地文件，调用方拿到对象后自己决定怎么用）。
    ///
    /// 实现上是把 JSON 落到临时目录再走一遍 <see cref="Load"/>：Load 里那套「大小写兼容 /
    /// 旧字段名兼容 / 类型兜底」的解析逻辑写得很长，复用它比自己再写一份反序列化安全得多。
    /// </summary>
    public static AppConfig LoadFromJson(string json, string dir)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ds-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            File.WriteAllText(Path.Combine(tmp, "config.json"), json);
            var cfg = Load(tmp);
            cfg._path = Path.Combine(dir, "config.json");
            return cfg;
        }
        catch { return Load(dir); }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string json = JsonSerializer.Serialize(this, JsonOpts);
            // 落盘前把所有密钥换成密文：磁盘上不留明文，也不能靠「复制 config.json」搬走 Key
            json = SealDocument(json);

            // 原子落盘：先写同目录的临时文件，再整体替换。
            // 以前是 File.WriteAllText 直接覆盖 —— 写到一半断电 / 被杀进程，config.json 就是半截 JSON，
            // 下次启动解析失败走 catch 用默认值，用户的 Key、混合 Agent、语音设置会一次性全丢。
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(_path))
            {
                // 顺手留一份上一版：新文件万一本身有问题，还能手动回滚（升级流程也用这个文件名）
                try { File.Copy(_path, _path + ".bak", true); } catch { }
                try { File.Replace(tmp, _path, null, true); }
                catch
                {
                    // 目标被占用等情况下 Replace 会失败：退回覆盖写，至少别把临时文件留在那儿
                    File.Copy(tmp, _path, true);
                    try { File.Delete(tmp); } catch { }
                }
            }
            else
            {
                File.Move(tmp, _path);
            }
        }
        catch
        {
            // 忽略写失败
        }
    }

    // ------------------------------------------------------------ 密钥封存 ----

    /// <summary>遍历 JSON 里所有字符串字段，命中密钥名的交给回调处理。</summary>
    private static void WalkSecrets(JsonNode? node, Action<JsonObject, string, string> onSecret)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var kv in obj.ToList())
                {
                    if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        if (IsSecretName(kv.Key) && s.Length > 0) onSecret(obj, kv.Key, s);
                    }
                    else WalkSecrets(kv.Value, onSecret);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr) WalkSecrets(item, onSecret);
                break;
        }
    }

    /// <summary>把磁盘上的密文换回明文（内存里用）。返回可继续解析的 JSON 文本。</summary>
    private static string UnsealDocument(string json, AppConfig cfg)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); } catch { return json; }
        if (node == null) return json;

        bool plain = false, failed = false;
        WalkSecrets(node, (obj, key, val) =>
        {
            if (SecretBox.IsSealed(val))
            {
                if (SecretBox.TryOpen(val, out var opened)) obj[key] = opened;
                else { failed = true; obj[key] = ""; }
            }
            else plain = true;   // 老版本遗留的明文
        });

        cfg.HadPlaintextSecrets = plain;
        cfg.KeyUnreadable = failed;
        return node.ToJsonString();
    }

    /// <summary>落盘前的封存。已经是密文的不重复加密（否则每次保存都套一层，越套越深）。</summary>
    private static string SealDocument(string json)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); } catch { return json; }
        if (node == null) return json;

        WalkSecrets(node, (obj, key, val) =>
        {
            if (SecretBox.IsSealed(val)) return;
            obj[key] = SecretBox.Seal(val);
        });

        return node.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    /// <summary>
    /// 抽出「只含密钥」的一份 JSON（保持原结构，方便解回来后按同样的路径塞回去）。
    /// 同步时把它整体加密，服务器拿到的只是一段密文。
    /// </summary>
    public string ExtractSecretsJson()
    {
        var src = JsonSerializer.SerializeToNode(this, JsonOpts);
        var pruned = PruneSecrets(src);
        return pruned?.ToJsonString() ?? "{}";
    }

    private static JsonNode? PruneSecrets(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var keep = new JsonObject();
                bool hasSecret = false;
                foreach (var kv in obj)
                {
                    if (kv.Value is JsonValue v && v.TryGetValue<string>(out var sv))
                    {
                        if (IsSecretName(kv.Key) && sv.Length > 0) { keep[kv.Key] = sv; hasSecret = true; }
                        continue;
                    }
                    var child = PruneSecrets(kv.Value);
                    if (child is JsonObject co && co.Count > 0) { keep[kv.Key] = co; hasSecret = true; }
                    else if (child is JsonArray ca && ca.Count > 0) { keep[kv.Key] = ca; hasSecret = true; }
                }
                // 混合 Agent / 供应商是靠 id 对应回去的：只留 Key 不留 id，解回来就对不上号
                if (hasSecret && obj.TryGetPropertyValue("Id", out var idv) && idv is JsonValue idval)
                    keep["Id"] = idval.DeepClone();
                else if (hasSecret && obj.TryGetPropertyValue("id", out var idv2) && idv2 is JsonValue idval2)
                    keep["id"] = idval2.DeepClone();
                return keep;
            case JsonArray arr:
                var list = new JsonArray();
                foreach (var item in arr)
                {
                    var c = PruneSecrets(item);
                    if (c is JsonObject co2 && co2.Count > 0) list.Add(co2);
                }
                return list;
        }
        return null;
    }

    /// <summary>从 JSON 里彻底删掉密钥字段（同步用的那份绝不能带 Key 出去）。</summary>
    private static void StripSecrets(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    if (IsSecretName(key)) { obj.Remove(key); continue; }
                    StripSecrets(obj[key]);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr) StripSecrets(item);
                break;
        }
    }

    /// <summary>
    /// 把本机的密钥补进「从云端还原的配置」里。
    ///
    /// 云端那份从来不带 Key（<see cref="ToSyncJson"/> 同步前就删干净了），所以还原设置时
    /// 密钥一律以本机为准 —— 否则「从云端恢复」会把另一台机器上本就没有的 Key 覆盖成本机空值。
    /// </summary>
    public void CarrySecretsTo(AppConfig dst)
    {
        if (ReferenceEquals(dst, this)) return;

        dst.ApiKey = ApiKey;
        dst.ImageApiKey = ImageApiKey;
        dst.VisionApiKey = VisionApiKey;
        dst.VideoApiKey = VideoApiKey;
        dst.AudioApiKey = AudioApiKey;
        dst.AsrApiKey = AsrApiKey;
        dst.TtsApiKey = TtsApiKey;
        dst.VideoUnderstandApiKey = VideoUnderstandApiKey;
        dst.CounterApiKey = CounterApiKey;

        if (Worker?.ApiKey.Length > 0) dst.Worker.ApiKey = Worker.ApiKey;

        foreach (var kv in ApiProfiles)
        {
            if (dst.ApiProfiles.TryGetValue(kv.Key, out var p) && kv.Value.ApiKey.Length > 0)
                p.ApiKey = kv.Value.ApiKey;
        }

        foreach (var h in HybridAgents)
        {
            var t = dst.HybridAgents.FirstOrDefault(x =>
                string.Equals(x.Id, h.Id, StringComparison.OrdinalIgnoreCase));
            if (t == null) continue;

            if (h.ApiKey.Length > 0) t.ApiKey = h.ApiKey;
            CopySlotKey(h.ChatAdv, t.ChatAdv);
            CopySlotKey(h.VisionAdv, t.VisionAdv);
            CopySlotKey(h.ImageAdv, t.ImageAdv);
            CopySlotKey(h.VideoAdv, t.VideoAdv);
            CopySlotKey(h.AudioAdv, t.AudioAdv);
            CopySlotKey(h.TtsAdv, t.TtsAdv);
            CopySlotKey(h.VideoUnderstandAdv, t.VideoUnderstandAdv);
        }
    }

    private static void CopySlotKey(HybridAgent.HybridSlotApi? from, HybridAgent.HybridSlotApi? to)
    {
        if (from == null || to == null) return;
        if (from.Key.Length > 0) to.Key = from.Key;
    }
}

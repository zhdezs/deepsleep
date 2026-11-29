using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

/// <summary>deepsleep 内核：所有状态与逻辑都在这里，完全不含任何界面类型。</summary>
public sealed partial class Kernel
{
    /// <summary>界面文件通过这个虚拟主机名访问（外壳把 ui\ 目录映射到 app.local）。</summary>
    public const string UiHost = "app.local";

    /// <summary>data 目录的虚拟主机名（图片等本地文件用，避免 HTML 读不到磁盘）。</summary>
    public const string DataHost = "data.local";

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>内核 → 界面的事件通道。字符串是完整 JSON，外壳只管转发。</summary>
    public event Action<string>? Push;

    private readonly Engine _engine = new();
    private readonly Agent _agent;
    private readonly Agent _clusterAgent;
    private AppConfig _config = new();

/// <summary>Router 与 Worker 各自的接口配置，默认跟随主模型。</summary>
    /// <summary>
    /// 当前真正生效的配置：选了混合 Agent 就用它把六个槽位全覆盖掉。
    /// 这是整个混合 Agent 的接入点 —— 只在这里换配置，Agent / Engine 主循环一行都不用改，
    /// 所以「六个模型共享上下文」是天然成立的（同一条会话历史，只是每步换了个模型）。
    /// </summary>
    private AppConfig EffectiveCfg => _config.WithHybrid(EffectiveHybrid);
    private AppConfig RouterCfg => EffectiveHybrid is { } h
        ? _config.WithHybrid(h)
        : _config.WithBinding(_config.Router);
    /// <summary>
    /// 当前生效的混合 Agent。全新安装（没选过、也没填过任何 Key）直接落到官方「默认」：
    /// 它对未登录设备也是可用的（5 个会话 × 每会话 10 条），省掉「先去设置里配一家」的门槛。
    /// </summary>
    private HybridAgent? EffectiveHybrid
    {
        get
        {
            var h = _config.ActiveHybridAgent;
            if (h == null && _config.ActiveHybrid.Trim().Length == 0 && _config.ApiKey.Trim().Length == 0)
                h = HybridDefaults.Default(_config.GatewayToken);
            return h;
        }
    }
    /// <summary>
    /// 当前生效的是不是官方内置「默认」。是的话，模型名一律不往界面送：
    /// 用户不需要知道后端具体调了哪家模型，界面上只看得到「默认」。
    /// 用户自己配的混合 Agent 不受影响（那是他自己填的，该显示就显示）。
    /// </summary>
    private bool HideModelTag => EffectiveHybrid is { } h && (h.BuiltIn || HybridDefaults.IsDefaultId(h.Id));

    /// <summary>界面可见的模型标记：内置「默认」下永远是空串。</summary>
    private string ShownModelTag(Agent a) => HideModelTag ? "" : a.ModelTag;

    private AppConfig WorkerCfg => _config.WithBinding(_config.Worker);
    private string _dataDir = "";
    /// <summary>Session 数据库：每个会话一个独立文件 + 可查询索引，供 Router / Watchdog 后续使用。</summary>
    internal SessionStore Sessions { get; private set; } = null!;
    private string _lastTime = "";
    /// <summary>要等界面连上之后才弹的提示（构造阶段 Toast 没人收）。</summary>
    private string _pendingNotice = "";
    /// <summary>初始提示词（AGENT.md 去注释后的正文）：所有对话共享。</summary>
    private string _agentMd = "";
    private int _tab;                                  // 0 = AI 助手，1 = Agent 集群
    private readonly List<Conversation> _agentConvs = new();
    private readonly List<Conversation> _counterConvs = new();   // 以理服人（当前界面不显示，仅原样保留）
    private readonly List<Conversation> _clusterConvs = new();
    private Conversation _agentCur = null!;
    private Conversation _clusterCur = null!;
    private int _nextConvNo = 1;
    private int _nextAgentSid = 1;
    private int _nextCounterSid = 1;
    private int _nextClusterSid = 500001;
    /// <summary>Router 会话 id 段（550001+）：与集群会话(500001+)、Worker(600001+) 都不重叠，避免串号。</summary>
    private int _nextRouterSid = 550001;
    /// <summary>Worker 会话 id 段（600001+）：子智能体各占一个隔离会话。</summary>
    private int _nextWorkerSid = 600001;
    private string _agentBackendBefore = "auto";
    private bool _llmOnline;
    private UpdateInfo? _pendingUpdate;
    /// <summary>_pendingUpdate 是按哪条「更新线路」检查到的（Gitee 优先=true）。线路被用户改掉后旧结果作废。</summary>
    private bool _pendingGiteeRoute = true;
    private bool _updateRunning;
    private CancellationTokenSource? _updateCts;

    private readonly object _gate = new();
    private readonly Dictionary<int, RunState> _agentStates = new();
    private readonly Dictionary<int, RunState> _clusterStates = new();
    private readonly Dictionary<int, CancellationTokenSource> _agentCts = new();
    private readonly Dictionary<int, CancellationTokenSource> _clusterCts = new();
    private readonly Dictionary<int, ChatItem> _streamItems = new();
    private readonly Dictionary<int, ChatItem> _agentThinking = new();
    /// <summary>会话 id → 最近一次模型思考全文（正文气泡上折叠展示用，正文一出来就清掉）。</summary>
    private readonly Dictionary<int, string> _agentThoughts = new();
    private readonly Dictionary<int, string> _clusterThoughts = new();
    private readonly Dictionary<int, ChatItem> _agentWorking = new();
    private readonly Dictionary<int, ChatItem> _clusterThinking = new();
    private readonly Dictionary<int, ChatItem> _clusterStreamItems = new();
    private readonly Dictionary<int, ClusterRun> _clusterRuns = new();
    private readonly Dictionary<string, TaskCompletionSource<AskResult>> _asks = new();
    private List<SkillInfo> _skills = new();
    private Timer? _saveTimer;
    private Timer? _llmTimer;
    private MemoryStore? _memory;

    private static readonly string[] ClusterColors =
    {
        "#7C4DFF", "#00B89F", "#F57C00", "#E91E63", "#009688",
        "#8E44AD", "#394B8E", "#C02828", "#2E7D32", "#6D4C41",
    };

    public Kernel()
    {
        _agent = new Agent(_engine);
        _clusterAgent = new Agent(_engine)
        {
            RunMode = "boom",
            DataDir = "",
            Streaming = true,
            MaxConcurrentCalls = 4,
            AutoRemember = false,
        };
        // 「拆分任务」：主助手可以直接把活拆出去并行做，不再需要用户手动配一个集群
        _agent.SplitRunner = RunSplitAsync;
        _clusterAgent.SplitRunner = RunSplitAsync;
    }

    public AppConfig Config => _config;
    public string DataDir => _dataDir;
    public int Tab => _tab;
    public Conversation CurrentAgentConv => _agentCur;
    public Conversation CurrentClusterConv => _clusterCur;

    // 启动

    /// <summary>初始化内核：加载配置、记忆、技能、历史对话，并开始后台探测。</summary>
    public void Init(string dataDir)
    {
        _dataDir = dataDir;
        Directory.CreateDirectory(_dataDir);
        Sessions = new SessionStore(_dataDir);
        SyncSessionSidCounters();
        _engine.SetModelDir(_dataDir);
        _config = AppConfig.Load(_dataDir);
        // 老版本的 config.json 里 Key 是明文：读到明文就立刻重写一次，封存成密文再留在磁盘上。
        if (_config.HadPlaintextSecrets) _config.Save();
        // 从别的电脑 / 别的 Windows 账户复制过来的配置，密钥解不开（DPAPI 只认本机本用户）。
        // 构造阶段界面还没连上，先存着，等 Boot 推完首屏再弹。
        if (_config.KeyUnreadable)
            _pendingNotice = "配置里的密钥无法解密（多半是从别的电脑复制的），请重新填写 API Key。";
        // 内置「默认」Agent 的 Key 是服务器签发的匿名设备令牌：没配自己家的 Key 就补领一次，
        // 不然首次发消息会因为没令牌被网关挡回 401。
        if (_config.ApiKey.Trim().Length == 0) EnsureGatewayToken();
        // 已登录的机器启动时对一次云端：上次可能是在另一台电脑上改的设置。
        // 延迟几秒再跑，别跟窗口初始化抢资源；只有全新安装才会自动应用，已有配置只提示。
        if (_config.GatewayLoggedIn)
            _ = Task.Run(async () => { await Task.Delay(4000).ConfigureAwait(false); AutoSyncOnLogin(); });
        _engine.ApplyConfig(EffectiveCfg);
        try { ExtensionStore.PurgeBuiltins(_dataDir); } catch { }
        // 内置皮肤随程序分发，复制到 data\skins。首启用 ArkUI 那套（界面只有这一套浅色设计）。
        bool firstRun = !File.Exists(Path.Combine(_dataDir, "extensions.json"));
        try
        {
            ExtensionStore.SeedBuiltins(_dataDir, Path.Combine(AppContext.BaseDirectory, "assets", "skins"));
        }
        catch { }
        if (firstRun)
        {
            try { ExtensionStore.SetActiveSkin(_dataDir, "openharmony-arkui"); }
            catch { }
        }

        _agent.DataDir = _dataDir;
        _memory = new MemoryStore(_dataDir);
        _memory.Load();
        _agent.Memory = _memory;
        _agent.ApplyConfig(RouterCfg);
        if (_config.UseOllama) _agent.Backend = "llm";
        _agent.MultimodalMain = EffectiveCfg.MultimodalMain;
        _agent.WebSearchEnabled = _config.WebSearch;
        // 初始提示词（data\AGENT.md）：所有对话共享，会话里不可改，只有设置里能改
        _agentMd = LoadAgentMd();
        _agent.CustomPrompt = _agentMd;
        _agent.MessageAdded += OnAgentMessage;
        _agent.DeltaAdded += OnAgentDelta;
        _agent.ToolStarted += OnAgentToolStarted;
        _agent.ReasoningAdded += OnAgentReasoning;
        _agent.ReasoningStreaming += OnAgentReasoningStreaming;
        _agent.StatusNote += OnAgentStatusNote;
        _agent.ConfirmRequested += ConfirmCommandAsync;
        _agent.SkillUsed += OnSkillUsed;
        _agent.ContextCompacted += OnAgentCompacted;
        _agent.TodoChanged += OnAgentTodo;
        _agent.UsageChanged += OnAgentUsage;

        _skills = SkillStore.Load(_dataDir);
        _agent.Skills = _skills;
        // 已启用的 .dslt 自定义工具：启动就灌给 Agent，否则它不知道有这些工具可用
        RefreshAgentTools();
        // deepsleep 知识库：内置文档（assets/knowledge/）+ 用户自建（data/knowledge/）。
        // 只注入一份目录索引，细节由「查知识库」工具按需取回；极速模式完全不用它。
        var kb = KnowledgeBase.Load(_dataDir);
        _agent.Knowledge = kb;
        _clusterAgent.Knowledge = kb;

        _clusterAgent.DataDir = _dataDir;
        _clusterAgent.Memory = _memory;
        _clusterAgent.ApplyConfig(EffectiveCfg);
        if (_config.UseOllama) _clusterAgent.Backend = "llm";
        _clusterAgent.MultimodalMain = EffectiveCfg.MultimodalMain;
        _clusterAgent.WebSearchEnabled = _config.WebSearch;
        _clusterAgent.CustomPrompt = _agentMd;
        _clusterAgent.MessageAdded += OnClusterMessage;
        _clusterAgent.DeltaAdded += OnClusterDelta;
        _clusterAgent.SkillUsed += OnSkillUsed;
        _clusterAgent.ReasoningAdded += OnClusterReasoning;
        _clusterAgent.ReasoningStreaming += OnClusterReasoningStreaming;
        _clusterAgent.StatusNote += OnAgentStatusNote;
        _clusterAgent.ContextCompacted += OnClusterCompacted;
        _clusterAgent.UsageChanged += OnClusterUsage;

        // 连接器：磁盘上连过哪个账号，就给 Agent 装上对应工具
        RefreshConnectors();
        // Blender 连接器：第一次启动自动连一次（探测到 exe 并验版本，写进 connectors.json）。
        // 以前只把路径写进配置、工具照样能调，等于"连不连无所谓"；现在没连上工具就不出现。
        if (ConnectorStore.Token(_dataDir, "blender").Length == 0)
        {
            try
            {
                string hint = string.IsNullOrWhiteSpace(_config.BlenderPath) ? null : _config.BlenderPath;
                string? found = BlenderConnector.Detect(hint);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    // 探测结果可能带混合斜杠：存盘前归一化，免得以后当命令行参数被引号/反斜杠坑到
                    string exe = found;
                    try { exe = Path.GetFullPath(found); } catch { }
                    var probe = new BlenderConnector { Path = exe };
                    // 用 Task.Run 包一层：Init 在 UI 线程上跑，直接同步等 async 会撞上同步上下文死锁
                    var (ok, _, ver) = Task.Run(() => probe.ValidateAsync()).GetAwaiter().GetResult();
                    probe.Dispose();
                    _config.BlenderPath = exe;
                    _config.Save();
                    if (ok) ConnectorStore.Save(_dataDir, "blender", exe, ver);
                    RefreshConnectors();
                }
            }
            catch { /* 找不到就留空，等用户在设置里连 */ }
        }
        // Worker 名单：第一次跑就种一份常用角色，之后完全由用户增删（workers.json）
        LoadSeats();
        if (SeatsJson().Count == 0)
        {
            foreach (var (role, note) in new[]
                     {
                         ("前端", "界面、样式、交互"),
                         ("后端", "接口、数据、内核逻辑"),
                         ("文档", "README、帮助文档、发布说明"),
                         ("调研", "查资料、对比方案、给结论"),
                     })
                WorkerAdd(role, note);
        }
        _clusterAgent.ToolStarted += OnClusterToolStarted;
        _clusterAgent.Skills = _skills;
        string workspace = Path.Combine(_dataDir, "cluster_workspace");
        Directory.CreateDirectory(workspace);
        _clusterAgent.ExtraPrompt = ClusterExtraPrompt(workspace);

        LoadConversations();
        RestoreRuntimeState();

        _ = ProbeLlmAsync();
        _llmTimer = new Timer(_ => _ = ProbeLlmAsync(), null, 30000, 30000);
        _ = AutoCheckUpdateAsync();

        // 先清掉上次遗留的僵尸 Worker，再开看门狗盯着本轮的
        ReapOrphanWorkers();
        StartWatchdog();
        // 触发器（定时 / 文件变化）—— 到点就把一句话交给 Router
        LoadTriggers();
        StartTriggerLoop();
    }

    /// <summary>界面加载完成后调用：把全部初始状态一次性推过去。</summary>
    public void Boot()
    {
        var cur = TabConv(_tab);
        Emit(new Dictionary<string, object?>
        {
            ["ev"] = "boot",
            ["version"] = Updater.CurrentVersion,
            // 内部构建号 + 代号：界面标题/关于里显示成 v3.2.3 · nebula.4，
            // 同版本号重新打包时一眼看出手上装的是第几次构建
            ["build"] = Updater.CurrentBuild,
            ["code"] = Updater.CurrentCode,
            ["display"] = Updater.CurrentDisplay,
            ["dataDir"] = _dataDir,
            ["os"] = Environment.OSVersion.VersionString,
            ["tab"] = _tab,
            ["convs"] = ConvListJson(_tab),
            ["conv"] = ConvJson(cur),
            ["todo"] = TodoPayload(_tab == 1 ? _clusterCur.Sid : _agentCur.Sid),
            ["items"] = cur.Items.Select(ItemJson).ToList(),
            ["status"] = StatusJson(_tab),
            ["agents"] = AgentsJson(_tab),
            ["settings"] = SettingsJson(),
            ["prompts"] = PromptTemplates.Select(t => new { name = t.Name, prompt = t.Prompt }).ToList(),
            ["clusterTemplates"] = ClusterTemplates.Select(t => new
            {
                name = t.Name,
                members = t.Members.Select(m => new { role = m.Role, task = m.Task }).ToList(),
            }).ToList(),
            ["skills"] = SkillsJson(),
            // 上次联网拉到的模型列表（按 API 地址缓存）：界面一启动就能显示，不用等网络
            ["models"] = ModelCacheJson(),
            ["pet"] = _config.PetEnabled,
            ["update"] = _pendingUpdate == null ? null : UpdateJson(_pendingUpdate),
        });

        // 首屏推完才弹：构造阶段的 Toast 没人收
        if (_pendingNotice.Length > 0)
        {
            Toast(_pendingNotice, "warn");
            _pendingNotice = "";
        }
    }

    /// <summary>桌宠拖拽结束：记住位置（外壳直接调，避免多绕一层协议）。</summary>
    public void NotePetPosition(int x, int y)
    {
        _config.PetX = x;
        _config.PetY = y;
        _config.Save();
    }

    /// <summary>桌宠开关（外壳右键菜单「隐藏桌宠」调用）。</summary>
    public void SetPetVisible(bool on) => SetPetEnabled(on);

    /// <summary>关闭前保存（外壳在窗口关闭时调用）。</summary>
    public void Shutdown()
    {
        try { _engine.SaveModels(); } catch { }
        try { SaveAll(); } catch { }
        try { _llmTimer?.Dispose(); } catch { }
        try { _saveTimer?.Dispose(); } catch { }
        StopWatchdog();
        StopTriggerLoop();
    }

    // 前后端协议

    /// <summary>处理一条前端命令，返回 JSON 结果（{"id":1,"ok":true}）。</summary>
    public async Task<string> InvokeAsync(string json)
    {
        int id = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // 必须先看类型再转：JsonElement.TryGetInt32 遇到字符串会抛 InvalidOperationException，
            // 而不是返回 false。混合 Agent 的命令历史上把 agent id 也叫 "id"，前端一塞字符串
            // 就会让整条命令在这里炸掉 —— 界面表现就是「点了没反应」。
            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number
                && idEl.TryGetInt32(out int v)) id = v;
            string cmd = GetStr(root, "cmd") ?? "";
            await DispatchAsync(cmd, root).ConfigureAwait(false);
            return JsonSerializer.Serialize(new { id, ok = true }, Json);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { id, ok = false, err = ex.Message }, Json);
        }
    }

    private async Task DispatchAsync(string cmd, JsonElement a)
    {
        switch (cmd)
        {
            case "boot": Boot(); break;
            case "tab": SetTab(GetInt(a, "tab", 0)); break;

            case "newConv": NewConversation(GetInt(a, "kind", TabKind)); break;
            case "selectConv": SelectConversation(GetInt(a, "kind", TabKind), GetInt(a, "sid", 0)); break;
            case "renameConv": RenameConversation(GetInt(a, "sid", 0), GetStr(a, "title") ?? ""); break;
            case "deleteConv": DeleteConversation(GetInt(a, "sid", 0)); break;
            case "pinConv": PinConversation(GetInt(a, "sid", 0), GetBool(a, "pinned")); break;
            case "moveConv": MoveConversation(GetInt(a, "sid", 0), GetInt(a, "dir", 0)); break;
            case "searchConv": SearchConversations(GetInt(a, "kind", TabKind), GetStr(a, "q") ?? ""); break;

            case "send": await SendAsync(GetInt(a, "kind", TabKind), GetStr(a, "text") ?? "",
                                         GetStr(a, "target") ?? "main").ConfigureAwait(false); break;
            case "stop": StopRun(GetInt(a, "kind", TabKind)); break;
            case "resume": await ResumeAsync(GetInt(a, "kind", TabKind)).ConfigureAwait(false); break;
            case "regenerate": await RegenerateAsync(GetInt(a, "kind", TabKind)).ConfigureAwait(false); break;
            case "clear": ClearConversation(GetInt(a, "kind", TabKind)); break;
            case "deleteMsg": DeleteMessage(GetInt(a, "kind", TabKind), GetStr(a, "item") ?? ""); break;

            case "setMode": SetAgentMode(GetStr(a, "mode") ?? "work"); break;
            case "setFast": SetFast(GetBool(a, "on")); break;
            case "setLocal": SetLocal(GetBool(a, "on")); break;
            case "setSearch": SetSearch(GetBool(a, "on")); break;
            case "setReasoning": SetReasoningLevel(GetStr(a, "level") ?? "high"); break;
            case "setAutoCheck": SetAutoCheck(GetBool(a, "on")); break;
            case "attach": AttachFile(GetInt(a, "kind", TabKind), GetStr(a, "path") ?? ""); break;
            case "openPath": OpenPath(GetStr(a, "path") ?? ""); break;
            case "openUrl": OpenUrl(GetStr(a, "url") ?? ""); break;

            case "memoryGet": EmitMemory(); break;
            case "memorySave": SaveMemory(GetStr(a, "text") ?? ""); break;
            case "memoryClear": ClearMemory(); break;

            case "skills": EmitSkills(); break;
            case "skillInstallUrl": await InstallSkillUrlAsync(GetStr(a, "url") ?? "").ConfigureAwait(false); break;
            case "skillInstallFolder": InstallSkillFolder(GetStr(a, "path") ?? ""); break;
            case "skillRemove": RemoveSkill(GetStr(a, "name") ?? ""); break;

            // 扩展：.dslt 自定义工具 / .dslp 皮肤包
            case "extList": EmitExtensions(); break;
            case "extInstall": ExtInstall(GetStr(a, "path") ?? ""); break;
            case "extRemove": ExtRemove(GetStr(a, "skin") ?? GetStr(a, "tool") ?? GetStr(a, "id") ?? ""); break;
            case "extToolToggle": ExtToolToggle(GetStr(a, "tool") ?? GetStr(a, "id") ?? "", GetBool(a, "on")); break;
            case "extSkinApply": ExtSkinApply(GetStr(a, "skin") ?? GetStr(a, "id") ?? ""); break;
            case "extPack": ExtPack(GetStr(a, "dir") ?? "", GetStr(a, "out") ?? ""); break;
            // 界面切回前台时重新扫盘：别的进程（双击安装扩展包）刚装完的工具能立刻出现
            case "extRescan": ExtRescan(); break;
            // 前端日志：界面没有控制台，异常/点击只能靠这条通道落盘
            case "uiLog": UiLog(GetStr(a, "text") ?? ""); break;
            // Session 数据库：列表 / 单条详情，供设置页与后续 Router、Watchdog 使用
            case "sessionList": EmitSessions(GetStr(a, "kind"), GetStr(a, "state")); break;
            case "sessionGet": EmitSession(GetInt(a, "sid", 0)); break;
            // Router / Worker 会话树 + 路由诊断（界面「设置 → SuperAgent 架构」）
            case "sessionTree": EmitSessionTree(); break;
            case "routeDecide": EmitRouteDecision(GetStr(a, "text")); break;
            // 输入框右侧的上下文用量环
            case "ctxUsage": EmitCtxUsage(); break;
            // 用量面板里改上下文上限（0 = 跟随模型）
            case "setCtxWindow": SetCtxWindow(GetInt(a, "window", 0)); break;

            case "settingsGet": EmitSettings(); break;
            case "settingsSave": SaveSettings(a); break;
            // 同账号设置同步：换台电脑登录，配置也跟着过来
            case "syncPull": SyncPull(); break;
            case "syncPush": SyncPush(); break;
            // 混合 Agent：一套档案配齐六个模型（对话/看图/画图/生视频/听音频/看视频）
            case "hybridList": EmitHybrid(); break;
            case "hybridSave": HybridSave(a); break;
            case "hybridDelete": HybridDelete(AgentIdOf(a)); break;
            case "hybridSelect": HybridSelect(AgentIdOf(a)); break;
            case "hybridTest": await HybridTestAsync(a).ConfigureAwait(false); break;
            // 官方网关账号：邮箱验证码登录（额度按账号算，未登录走 5×10 的匿名额度）
            case "gatewaySendCode": GatewaySendCode(GetStr(a, "email") ?? ""); break;
            // 第一次用验证码，之后用密码
            case "gatewayPasswordLogin": GatewayPasswordLogin(GetStr(a, "email") ?? "", GetStr(a, "password") ?? ""); break;
            case "gatewaySetPassword": GatewaySetPassword(GetStr(a, "password") ?? "", GetStr(a, "oldPassword") ?? ""); break;
            case "gatewayVerify": GatewayVerify(GetStr(a, "email") ?? "", GetStr(a, "code") ?? ""); break;
            case "gatewayLogout": GatewayLogout(); break;
            case "gatewayUsage": GatewayUsage(); break;
            // 按供应商保存的配置档案：一键恢复某家的 Key / 模型 / 协议
            case "apiRestore": RestoreProfile(GetStr(a, "url") ?? ""); break;
            // 对话框内直接换模型（不用进设置）
            case "apiSetModel": SetApiModel(GetStr(a, "model") ?? ""); break;
            // 绑定平台：联网拉模型列表 / 试连接（都在保存前就能用）
            case "apiModels": await FetchApiModelsAsync(a).ConfigureAwait(false); break;
            case "apiTest": await TestApiAsync(a).ConfigureAwait(false); break;
            // 一键绑定：走 OAuth 授权页拿 Key，直接落盘
            case "oauthBind": await OAuthBindAsync(a).ConfigureAwait(false); break;
            case "saveAgentMd": SaveAgentMd(GetStr(a, "text") ?? ""); break;
            case "installOllama": await InstallOllamaAsync().ConfigureAwait(false); break;
            case "setToken": SaveToken(GetStr(a, "token") ?? ""); break;

            // 连接器：把外部账号接进来（目前支持 GitHub），连上后 Agent 多一个同名工具
            case "connectorConnect": await ConnectorConnectAsync(a).ConfigureAwait(false); break;
            // 设备码登录（GitHub）：用户只在浏览器点一次授权，不用碰令牌
            case "connectorLogin": await ConnectorLoginAsync(a).ConfigureAwait(false); break;
            case "connectorLoginCancel": ConnectorLoginCancel(); break;
            case "connectorDisconnect": ConnectorDisconnect(a); break;
            case "connectorList": EmitConnectors(); break;

            // 触发器：定时 / 每天 / 文件变动 → 一句话交给 Router
            case "triggerList": EmitTriggers(); break;
            case "triggerAdd": TriggerAdd(a); break;
            case "triggerRemove": TriggerRemove(GetStr(a, "trigger") ?? GetStr(a, "triggerId") ?? ""); break;
            case "triggerToggle": TriggerToggle(GetStr(a, "trigger") ?? "", GetBool(a, "on")); break;

            // Worker 名单（可增可删，Router 按角色挑选复用）
            case "workerList": EmitWorkers(); break;
            case "workerAdd": WorkerAdd(GetStr(a, "role") ?? GetStr(a, "name") ?? "", GetStr(a, "note") ?? ""); break;
            case "workerRemove": WorkerRemove(GetStr(a, "worker") ?? GetStr(a, "role") ?? ""); break;

            case "answer": Answer(GetStr(a, "askId") ?? "", GetBool(a, "yes"), GetBool(a, "remember")); break;
            case "clusterTemplate": await RunClusterTemplateAsync(GetInt(a, "index", -1)).ConfigureAwait(false); break;

            case "checkUpdate": await CheckUpdateAsync(true).ConfigureAwait(false); break;
            case "runUpdate": await RunUpdateAsync().ConfigureAwait(false); break;
            case "cancelUpdate": CancelUpdate(); break;

            case "openMain": Emit(new { ev = "openMain" }); break;
            case "petToggle": SetPetEnabled(GetBool(a, "on")); break;
            case "restarting": break;

            default: throw new InvalidOperationException("未知命令：" + cmd);
        }
    }

    // 事件推送

    private void Emit(object payload)
    {
        try { Push?.Invoke(JsonSerializer.Serialize(payload, Json)); } catch { }
    }

    private void Emit(Dictionary<string, object?> payload) => Emit((object)payload);

    private static string? GetStr(JsonElement a, string name)
    {
        // 防一手 default(JsonElement)：它的 ValueKind 是 Undefined，
        // 对它调 TryGetProperty会抛 InvalidOperationException。
        if (a.ValueKind != JsonValueKind.Object) return null;
        return a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static int GetInt(JsonElement a, string name, int fallback)
    {
        if (a.ValueKind != JsonValueKind.Object) return fallback;
        // 同 InvokeAsync：类型不对时 TryGetInt32 会抛，不该让一条命令因为多余字段崩掉
        return a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
               && v.TryGetInt32(out int n) ? n : fallback;
    }

    private static double GetDbl(JsonElement a, string name, double fallback)
    {
        if (a.ValueKind != JsonValueKind.Object) return fallback;
        return a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
               && v.TryGetDouble(out double n) ? n : fallback;
    }

    /// <summary>
    /// 混合 Agent 的 id。早年这个参数就叫 "id"，和请求自带的数字 id 撞名，前端一传字符串
    /// 整个 invoke 就抛异常。现在统一叫 agentId；老界面传字符串 id 也照样认。
    /// </summary>
    private static string AgentIdOf(JsonElement a)
    {
        if (a.ValueKind != JsonValueKind.Object) return "";
        string? s = GetStr(a, "agentId");
        if (s != null) return s.Trim();
        if (a.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String) return (v.GetString() ?? "").Trim();
        return "";
    }

    private static bool GetBool(JsonElement a, string name)
    {
        if (!a.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.GetDouble() != 0,
            JsonValueKind.String => v.GetString() is "true" or "1" or "on" or "yes",
            _ => false,
        };
    }

    // JSON 构造

    private int TabKind => _tab == 1 ? 2 : 0;

    private Conversation TabConv(int tab) => tab == 1 ? _clusterCur : _agentCur;

    private static Dictionary<string, object?> ConvJson(Conversation c) => new()
    {
        ["sid"] = c.Sid,
        ["kind"] = c.Kind,
        ["title"] = c.Title,
        ["pinned"] = c.IsPinned,
        ["created"] = c.Created,
        ["count"] = c.Items.Count,
    };

    private List<Dictionary<string, object?>> ConvListJson(int tab)
    {
        var list = tab == 1 ? _clusterConvs : _agentConvs;
        var cur = tab == 1 ? _clusterCur : _agentCur;
        var pinned = list.Where(c => c.IsPinned).Select(ConvJson);
        var rest = list.Where(c => !c.IsPinned).Select(ConvJson);
        return pinned.Concat(rest).Select(d => { d["current"] = (int)(d["sid"] ?? 0) == cur.Sid; return d; }).ToList();
    }

    private Dictionary<string, object?> ItemJson(ChatItem it) => new()
    {
        ["id"] = it.Id,
        ["sessionId"] = it.SessionId,
        ["self"] = it.IsSelf,
        ["sys"] = it.IsSys,
        ["text"] = it.Text,
        ["meta"] = it.Meta,
        ["time"] = it.TimeStr,
        ["showTime"] = it.ShowTime,
        ["avatar"] = it.AvatarText,
        ["selfAvatar"] = it.SelfAvatarText,
        ["color"] = it.AvatarColor,
        ["thinking"] = it.Thinking,
        ["opacity"] = it.ThinkingOpacity,
        ["image"] = ImageUrl(it.ImagePath),
        ["video"] = ImageUrl(it.VideoPath),
        ["attName"] = it.AttachmentName,
        ["attSize"] = it.AttachmentSize,
        ["speaker"] = it.Speaker,
        ["tool"] = it.ToolName,
        ["toolSummary"] = it.ToolSummary,
        ["toolDetail"] = it.ToolDetail,
        ["toolKind"] = it.ToolKind,
        ["thought"] = it.Thought,
        ["model"] = it.Model,
        ["workerSid"] = it.WorkerSid,
        ["accepted"] = it.Accepted,
    };

    /// <summary>把本地绝对路径换成界面能访问的虚拟主机 URL（data 目录外的文件先搬进 data）。</summary>
    public string? ImageUrl(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!File.Exists(path)) return null;
            string full = Path.GetFullPath(path);
            string root = Path.GetFullPath(_dataDir) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                string dir = Path.Combine(_dataDir, "uploads");
                Directory.CreateDirectory(dir);
                string dest = Path.Combine(dir, Path.GetFileName(full));
                File.Copy(full, dest, true);
                full = dest;
            }
            string rel = full[root.Length..].Replace('\\', '/');
            return $"https://{DataHost}/" + rel;
        }
        catch { return null; }
    }

    private List<object> SkillsJson() => _skills.Select(s => (object)new
    {
        name = s.Name,
        description = s.Description,
        path = s.Path,
        files = s.Files.Count,
    }).ToList();

    private Dictionary<string, object?> StatusJson(int tab)
    {
        int kind = tab == 1 ? 2 : 0;
        var conv = tab == 1 ? _clusterCur : _agentCur;
        var st = kind == 0 ? GetAgentState(conv.Sid) : GetClusterState(conv.Sid);
        return new Dictionary<string, object?>
        {
            ["kind"] = kind,
            ["conv"] = conv.Sid,
            ["state"] = StateName(st),
            ["busy"] = kind == 0 ? AgentBusy(conv.Sid) : ClusterBusy(conv.Sid),
            ["sendLabel"] = SendLabel(st),
            ["canRegenerate"] = st == RunState.Idle,
            ["status"] = kind == 0 ? AgentStatusText() : ClusterStatusText(),
            // 切会话时一并下发用量：底部那行 token / 工具通道要跟着当前会话换，不能停在上一轮
            ["usage"] = UsageJson(kind, conv.Sid),
        };
    }

    /// <summary>用量快照（token + 工具调用通道），同时给 status 与 usage 事件复用。</summary>
    private Dictionary<string, object?> UsageJson(int kind, int sid)
    {
        var a = kind == 2 ? _clusterAgent : _agent;
        var u = a.UsageFor(sid);
        return new Dictionary<string, object?>
        {
            ["prompt"] = u.Prompt,
            ["completion"] = u.Completion,
            ["cached"] = u.Cached,
            ["totalPrompt"] = u.TotalPrompt,
            ["totalCompletion"] = u.TotalCompletion,
            ["totalCached"] = u.TotalCached,
            ["calls"] = u.Calls,
            ["reported"] = u.Reported,
            ["channel"] = u.Channel,
            ["channelWhy"] = u.ChannelWhy,
            ["model"] = ShownModelTag(a),
        };
    }

    private static string StateName(RunState s) => s switch
    {
        RunState.Running => "running",
        RunState.Stopped => "stopped",
        _ => "idle",
    };

    private static string SendLabel(RunState s) => s switch
    {
        RunState.Running => "停止",
        RunState.Stopped => "恢复",
        _ => "发送",
    };

    private Dictionary<string, object?> SettingsJson() => new()
    {
        ["apiUrl"] = _config.ApiUrl,
        ["apiModel"] = _config.ApiModel,
        // 真正在用的模型：全新安装没填 Key 时，生效的是内置「默认」Agent。
        // 但内置「默认」不能露模型名 —— 只给名字「默认」，前端看到 modelHidden 就不再显示具体型号。
        ["effectiveModel"] = HideModelTag ? "" : (EffectiveHybrid is { } _eh ? _eh.ChatModel : _config.ApiModel),
        ["effectiveName"] = EffectiveHybrid is { } _eh2 ? (HideModelTag ? "默认" : _eh2.Name) : "本机默认",
        ["modelHidden"] = HideModelTag,
        ["apiKey"] = _config.ApiKey,
        ["apiFormat"] = _config.ApiFormat,
        // 混合 Agent：列表（含内置「默认」）、当前选中、网关账号状态
        ["hybridAgents"] = HybridListJson(),
        ["activeHybrid"] = _config.ActiveHybrid,
        ["gatewayAccount"] = _config.GatewayAccount,
        ["gatewayBound"] = _config.GatewayToken.Length > 0,
        ["ollamaModel"] = _config.OllamaModel,
        ["ollamaModelStrong"] = _config.OllamaModelStrong,
        ["ollamaUrl"] = _config.OllamaUrl,
        ["useOllama"] = _config.UseOllama,
        ["imageApiUrl"] = _config.ImageApiUrl,
        ["imageApiKey"] = _config.ImageApiKey,
        ["imageModel"] = _config.ImageModel,
        ["visionApiUrl"] = _config.VisionApiUrl,
        ["visionApiKey"] = _config.VisionApiKey,
        ["visionModel"] = _config.VisionModel,
        ["videoApiUrl"] = _config.VideoApiUrl,
        ["videoPollUrl"] = _config.VideoPollUrl,
        ["videoApiKey"] = _config.VideoApiKey,
        ["videoModel"] = _config.VideoModel,
        ["useFreeKey"] = _config.UseFreeKey,
        // 扩展：皮肤（CSS/变量/壁纸）与已装工具/皮肤清单
        ["skin"] = SkinPayload(),
        ["extTools"] = ExtToolsJson(),
        ["extSkins"] = ExtSkinsJson(),
        ["activeSkin"] = ExtensionStore.ActiveSkinId(_dataDir),
        ["multimodalMain"] = _config.MultimodalMain,
        ["updateUrl"] = _config.UpdateUrl,
        ["autoCheckUpdate"] = _config.AutoCheckUpdate,
        ["updateSource"] = _config.UpdateSource,
        // 界面语言：前端 applySettings 第一时间读它来切 i18n，缺了会一直停在中文
        ["language"] = _config.Language,
        ["petEnabled"] = _config.PetEnabled,
        ["agentMd"] = ReadAgentMdFile(),
        ["blenderPath"] = _config.BlenderPath,
        ["githubClientId"] = _config.GitHubClientId,
        // SuperAgent 的两个开关：入口自动路由 / 僵尸会话看门狗
        ["routerAuto"] = _config.RouterAuto,
        ["watchdogMinutes"] = _config.WatchdogMinutes,
        // Router / Worker 各自的模型绑定（前端设置里三选一：跟随主模型 / 单独指定）
        ["router"] = BindingJson(_config.Router),
        ["worker"] = BindingJson(_config.Worker),
        // Worker 名单（设置里可增删；Router 按角色复用它）
        ["workers"] = SeatsJson(),
        // 常驻 Router 的运行状态（主会话就是 Router，sid 即主会话 id）
        ["routerLive"] = new
        {
            sid = _agentCur?.Sid ?? 0,
            persistent = true,
            workers = SeatsJson().Count,
            model = HideModelTag ? "默认" : RouterCfg.ApiModel,
            workerModel = HideModelTag ? "默认" : WorkerCfg.ApiModel,
        },
        ["connectors"] = ConnectorsJson(),
        // 思考强度档位：off / low / medium / high（界面输入框的 ＋ 菜单里切换）
        ["reasoning"] = _config.ApiThinking
            ? (string.IsNullOrWhiteSpace(_config.ReasoningEffort) ? "high" : _config.ReasoningEffort)
            : "off",
        ["mode"] = _agent.RunMode,
        ["fast"] = _agent.FastMode,
        ["search"] = _agent.WebSearchEnabled,
        ["local"] = _agent.Backend == "local" || _clusterAgent.Backend == "local",
        ["llmOnline"] = _llmOnline,
        // 预设要把 Format 一起透出去：选了 Gemini 预设却带着 openai 格式发请求是必错的
        ["presets"] = FreePresets
            .Select(p => new { name = p.Name, url = p.Url, model = p.Model, format = p.Format })
            .ToList(),
        // 可绑定平台（选平台 → 领 Key → 拉模型 三步走）。自定义平台排在最后当兜底。
        // oauthId 有值表示这家开放了第三方 OAuth，界面会把入口显示成「一键绑定」而不是「按引导绑定」。
        ["platforms"] = Platforms
            .Append(CustomPlatform)
            .Select(p => new
            {
                name = p.Name,
                url = p.Url,
                format = p.Format,
                keyUrl = p.KeyUrl,
                quota = p.Quota,
                oauthId = OAuthFlow.Providers
                    .FirstOrDefault(o => o.ApiUrl == p.Url)?.Id,
            })
            .ToList(),
        // 支持「一键绑定」的平台（真 OAuth 授权，点一次同意就自动拿到 Key）。
        ["oauthProviders"] = OAuthFlow.Providers
            .Select(p => new { id = p.Id, name = p.Name, apiUrl = p.ApiUrl, format = p.Format, quota = p.Quota })
            .ToList(),
        ["oauthExplain"] = OAuthExplain,
        // 已保存过配置的供应商（只告诉界面「哪些有档、什么时候存的、模型是什么」，
        // 不含 Key —— 恢复由内核直接落盘，其它供应商的 Key 不必流到前端）。
        ["apiProfiles"] = _config.ApiProfiles
            .Where(kv => kv.Value != null && !string.IsNullOrWhiteSpace(kv.Value.ApiKey))
            .Select(kv => new
            {
                url = kv.Key,
                label = kv.Value!.Label,
                model = kv.Value.ApiModel,
                format = kv.Value.ApiFormat,
                updated = kv.Value.Updated,
                keyTail = kv.Value.ApiKey.Length > 4 ? kv.Value.ApiKey[^4..] : "",
            })
            .ToList(),
        ["freeKeyHint"] = FreeKeyHint,
        ["tokenSaved"] = Updater.HasToken,
    };

    // 小工具

    private string Now() => DateTime.Now.ToString("HH:mm");

    private bool ShouldShowTime()
    {
        string now = Now();
        if (now != _lastTime) { _lastTime = now; return true; }
        return false;
    }

    private static string Cap(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";

    private static string Clip(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    private static string WorkerAvatar(string name)
    {
        string t = name.Trim();
        return t.Length == 0 ? "A" : t.Length <= 2 ? t : t[..2];
    }

    private void Toast(string text, string level = "info")
        => Emit(new { ev = "toast", level, text });

    // 防抖保存

    private void ScheduleSave()
    {
        lock (_gate)
        {
            _saveTimer ??= new Timer(_ => SaveAllSafe(), null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(1000, Timeout.Infinite);
        }
    }

    private void SaveAllSafe()
    {
        try { SaveAll(); } catch { }
    }

    private void SaveAll()
    {
        if (_agentCur == null) return;
        SaveConversations();
        SaveRuntimeState();
    }
}
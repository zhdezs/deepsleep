using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

using TrollWrangler.CoreHost;

/// <summary>任务清单的一条。Status 只有三档：pending（待办）/ active（进行中）/ done（已完成）。</summary>
public sealed record TodoItem(string Text, string Status)
{
    public bool IsDone => Status == "done";
    public bool IsActive => Status == "active";
}

/// <summary>智能体消息（多轮上下文用）。Role：user / assistant / tool。</summary>
public sealed class AgentMessage
{
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    public string Meta { get; set; } = "";
    /// <summary>可选：界面卡片用的明细（写文件时是路径 + 内容）。 /// 只给界面看，不会饱给模型（避免把上下文撞爆）。</summary>
    public string Detail { get; set; } = "";
    /// <summary>可选：本消息附带一张本地图片（生成图片工具的结果）。</summary>
    public string? ImagePath { get; set; }
    /// <summary>可选：本消息附带一段本地视频（生成视频工具的结果）。</summary>
    public string? VideoPath { get; set; }
    /// <summary>可选：这条消息里给用户看的那句话。</summary>
    public string Say { get; set; } = "";
    /// <summary>这条回复由哪个模型产生（Worker 会话详情里显示；旧记录为空就不显示）。</summary>
    public string Model { get; set; } = "";
    public bool Archived { get; set; }
    /// <summary>这条 assistant 消息发起的原生工具调用（function calling）。 只在这一轮循环里用：不落盘 —— 会话重启后按纯文本历史续跑更稳， 也避免把上一家的 call_id 发给另一家接口。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<ApiToolCall>? ToolCalls { get; set; }
    /// <summary>role=tool 时对应哪次原生调用（OpenAI / Anthropic / Responses 靠它配对）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ToolCallId { get; set; }
    /// <summary>role=tool 时对应哪个函数名（Gemini 的回执只认名字）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ToolName { get; set; }
}

/// <summary>AI 助手核心：类似 Codex / Claude Code 的智能体循环。 通过 JSON 工具调用协议驱动，兼容 DeepSeek API 与本地 Ollama。</summary>
/// <remarks>partial：英文提示词单独放在 Agent.PromptEn.cs（Language = en 时整套替换）。</remarks>
public sealed partial class Agent
{
    public const string ToolCounter = "以理服人";
    public const string ToolRunCommand = "运行命令";
    public const string ToolPython = "运行Python脚本";
    public const string ToolImage = "生成图片";
    public const string ToolVideo = "生成视频";
    /// <summary>语音生成（TTS）：把一段文本合成为本地音频。登录 DeepSeek 后走 /v1/tools/tts。</summary>
    public const string ToolSpeak = "生成语音";
    /// <summary>语音识别（ASR）：把本地音频转成文字（麦克风录的音、或用户给的文件）。</summary>
    public const string ToolListen = "听录音";
    /// <summary>Blender 工具。它属于「Blender 连接器」：没连上本机 Blender 时这个工具的执行器是空的， 模型看不到、也调不动（而不是先调一次再被拒）。</summary>
    public const string ToolBlender = "Blender";
    public const string ToolGitHub = "GitHub";
    public const string ToolInstallExt = "安装扩展";
    public const string ToolMakeExt = "制作扩展";
    public const string ToolComputer = "操作电脑";
    public const string ToolVision = "看图";
    public const string ToolSearch = "网络搜索";
    public const string ToolResearch = "深度研究";
    public const string ToolFetch = "抓取网页";
    /// <summary>本地渲染：用本机 Chrome/Edge 无头模式把网页或一段 HTML 画成 PNG。</summary>
    public const string ToolRender = "渲染图片";
    public const string ToolOpenFile = "打开文件";
    public const string ToolReadFile = "读取文件";
    public const string ToolWriteFile = "写入文件";
    public const string ToolRemember = "记住";
    public const string ToolForget = "删除记忆";
    /// <summary>技能不是模型调用的「工具」，但界面上按同一套卡片展示（调用链默认折叠）。</summary>
    public const string ToolSkill = "技能";
/// <summary>拆分任务：把复杂任务拆给独立子智能体执行，最后汇总。</summary>
    public const string ToolSplit = "拆分任务";
    /// <summary>查 deepsleep 知识库。极速模式刻意不开放：多一次往返 + 长文本会拖慢响应。</summary>
    public const string ToolKnowledge = "查知识库";
    /// <summary>任务清单：多步任务的进度表，模型自己维护、界面实时打勾。</summary>
    public const string ToolTodo = "任务清单";
    /// <summary>设计稿：把一段 HTML/CSS 设计落成文件、按预设尺寸渲染成 PNG，并登记进设计稿面板（版本自动递增）。</summary>
    public const string ToolDesign = "设计稿";
    /// <summary>视频工作流：直接往画布上摆脚本 / 图片 / 视频 / 成片节点并连好线（坐标没给就自动排版）。</summary>
    public const string ToolWorkflow = "布置节点";
    /// <summary>检查点：列出「写入文件」留下的历史快照，或退回到其中一格（写坏了能撤回）。</summary>
    public const string ToolCheckpoint = "检查点";
    /// <summary>文心助手：用后台浏览器去问百度文心（不需要 API Key，但可能要被安全验证挡一下）。</summary>
    public const string ToolWenxin = "文心助手";
    /// <summary>本机 AI：调用用户在本机装的程序（豆包 CLI / Claude Code / 自写脚本）在背后答一次话。</summary>
    public const string ToolLocalAi = "本机 AI";

    /// <summary>
    /// 多模态设计模式的专用提示词：设计专家人设 + 出稿工作流。
    /// 叠在工作模式提示词前面，授权规则仍沿用 work（读写文件/跑命令都要用户批）。
    /// </summary>
    public const string DesignSystemPrompt =
        "【当前会话：多模态设计模式】\n" +
        "你是视觉设计师 + 前端工程师。目标不是讲怎么设计，而是每一轮都交付一份**能看、能改**的设计稿。\n\n" +
        "工作流（按顺序走，不要跳步）：\n" +
        "1. 定需求：先确定三件事——做什么（页面 / 界面 / 海报 / 封面 / 组件）、给谁看、什么尺寸。用户没说就选最合理的默认（网页 1440×900、手机界面 390×844、海报 1080×1440、方图 1080×1080），并在回复第一句说明你选了什么。\n" +
        "2. 读参考：用户贴了截图或参考图，先用「看图」读出它的布局结构、配色、字号层级、间距节奏，再动手；不要凭印象猜。\n" +
        "3. 出稿：写**完整 HTML + 内联 CSS**，然后调「设计稿」工具落盘并渲染预览。名称用稳定的短名（如「登录页」「春季海报」），改版沿用同名，版本会自动递增。\n" +
        "4. 自检：出稿后用「看图」打开预览 PNG 检查——文字有没有溢出或被裁、对比度够不够、层级清不清楚、有没有大片空白或元素挤在一起。有问题就改 HTML 重新出稿（同名 → 下一版），直到看得过去。\n" +
        "5. 交付：回复里给出版本号、预览图路径、源文件路径，再用 3~5 行说明关键决策（配色 / 字号 / 栅格 / 动效）和下一步可选项。\n\n" +
        "铁律：\n" +
        "- 不要只在回复里贴 HTML 代码就算完成，必须调「设计稿」真实产出文件与预览图。\n" +
        "- 不要用纯色方块或占位符冒充图片；需要配图就调「生成图片」，需要真实照片质感就用它。\n" +
        "- 一次只修一类问题，改完重新出稿；不要一口气改十处，否则版本无法对比。\n" +
        "- 用户说「再改改 / 换个风格 / 这里不行」时，沿用同名出下一版，不要另起新名字。\n" +
        "- 中文字体优先：-apple-system, \"PingFang SC\", \"Microsoft YaHei\", system-ui, sans-serif。\n" +
        "- 移动端稿按 390 宽度设计，正文不小于 12px，可点区域不小于 44px。\n" +
        "- 设计要克制：一套稿最多两个强调色、三档字号层级；不要堆渐变、阴影和圆角。\n" +
        "\n视频 / 分镜（另一条产出通道）：\n" +
        "- 用户要短片、广告、分镜、系列镜头时，用「布置节点」把结构直接摆到视频工作流画布上：" +
        "脚本（提示词）→ 视频（镜头）→ 成片；有首帧就加「图片」节点连到「首帧」口；已有素材就加「素材」节点（本地视频或图片），和生成镜头一起连到「成片」，按连线顺序剪成一条。坐标不用算，工具会按依赖自动排版。\n" +
        "- 一个镜头 = 一个视频节点，提示词写清主体、镜头运动、光线、时长感；比例默认 16:9，竖屏用 9:16。\n" +
        "- 片头字卡、数据图、流程演示这类「能算出来的画面」用「代码动画」节点（类型写 `代码`），本地渲染成片段，不调视频接口、不花额度；和素材一样连到「成片」的「视频」口。三种写法按优先级：① `渲染命令` 填一条命令行（任何程序都行，占位符 {out}/{frames}/{from}/{dur}/{fps}/{w}/{h}）；② `入口` 填 HTML / three.js 场景的绝对路径（页面要有 seekTo(t)+getCanvasDataURL()），内核用无头浏览器逐帧出片；③ `代码` 填 Python：`def draw(cv,t,i):` 里用 `cv.fill/gradient/rect/circle/line/poly/text/text_center`，末尾 `dsanim.run(draw)`。上游脚本的文字三种写法都能从环境变量 DS_TEXT 取。\n" +
        "- 用户手上有现成视频、想直接剪进成片（不重新生成）时：给「视频」节点填 `素材`（本地视频绝对路径）——它就是这一段，不调接口、不要 Key；或者单独摆「素材」节点。别让用户为了用一条已有视频去配视频 Key。\n" +
        "- 连线规则拿不准时，非极速模式先查知识库「视频工作流与节点连线」再动手；极速模式记住：脚本→视频用「提示词」、图片→视频用「首帧」、视频/素材→成片用「视频」，连线的「从/到」写节点数组下标（从 0 起），口写错线会被静默丢掉。\n" +
        "- 画布默认是预览态：只摆结构和连线，不渲染。生成和导出是两件事——「生成片段」（操作=运行）才调视频接口生成片段，「导出成片」只做剪辑合成、不调视频接口。**不要**自己调「操作=运行」或「操作=导出」花额度。\n" +
        "- 摆完先告诉用户「画布上有几段、每段是什么」，再让用户决定是否生成 / 导出；不要替用户点导出。\n";

    /// <summary>以理服人回怼引擎系统提示（GLM-4-Flash-250414 生成）。</summary>
    public const string CounterSystemPrompt =
        "你是「以理服人」回怼引擎，目标是让网络键盘侠破防、自取其辱。用户给你一句攻击言论，请生成一条回怼：\n" +
        "铁律：\n" +
        "1. 全文零脏话、零侮辱词（含谐音），违者作废；\n" +
        "2. 绝不附和、绝不认错、绝不当和事佬；\n" +
        "3. 必须引用对方原话里的关键片段（用「」括起来）逐条拆解、逐条打脸，具体指出对方哪句错、哪句站不住；\n" +
        "4. 语气要损、要阴阳怪气、居高临下、带刺但文明——像评论区老阴阳师，不像心理咨询师；\n" +
        "5. 2~4 行短句为主，结尾用句号/问号/感叹号；\n" +
        "6. 禁止书面套话（首先/其次/综上/不难发现/希望）和 AI 腔。\n" +
        "风格对照：\n" +
        "差（太客气像劝导员）：「你说得对，我理解你的心情」「建议你冷静下来好好沟通」\n" +
        "好（损且零脏话）：「『你懂个屁』四个字，把你有理说不出这件事描述得挺准确」「『你也配』？配不配不由你定，你这句除了嗓门大，没有任何信息量」「翻来覆去就这一句，词汇量跟你的人一样贫瘠」「你越急我越觉得好玩，继续，反正浪费的是你的时间」\n" +
        "只输出回怼内容本身，不要解释、不要 JSON。";

    private const int MaxTurns = 500;   // 工具调用无实际次数限制（仅作为防止失控的极高层安全网）
    private const int MaxToolOutput = 4000;
    // 界面卡片里那份可以更宽（点开「运行的命令」能看到完整输出），喂给模型的那份仍然按 MaxToolOutput 截断
    private const int MaxToolDisplay = 20000;
    private const int CommandTimeoutSeconds = 600;

    private readonly ApiClient _api = new();
    private readonly ApiClient _counterLlm = new();
    private readonly OllamaClient _ollama = new();
    private readonly ImageGenClient _image = new();
    private readonly VideoGenClient _video = new();
    private readonly VisionClient _vision = new();
    private readonly TtsClient _tts = new();
    private readonly AsrClient _asr = new();

    /// <summary>语音合成（流式朗读 / 打电话 / 「生成语音」工具共用这一份）。</summary>
    public TtsClient Tts => _tts;
    /// <summary>语音识别（麦克风输入 / 打电话 / 「听录音」工具共用这一份）。</summary>
    public AsrClient Asr => _asr;
    private readonly Engine _counter;
    private readonly ConcurrentDictionary<int, List<AgentMessage>> _sessions = new();

    /// <summary>
    /// 引导会话：用户在 AI 工作时点「引导」发来的话。线程安全地入队，
    /// 由 RunLoopAsync 在下一轮开头 drain 进 history —— 不打断当前这一轮，也不会撞上正在 foreach 的列表。
    /// </summary>
    /// 每条带一个 id：界面要在排队条上单条「复制 / 删除」，光有计数做不到。
    private sealed class GuideItem { public int Id; public string Text = ""; }
    private readonly ConcurrentDictionary<int, List<GuideItem>> _guidance = new();
    private readonly object _guideGate = new();
    private int _guideSeq;
    private readonly ConcurrentDictionary<int, List<AgentMessage>> _archives = new();
    /// <summary>每个会话的任务清单（多步任务的进度表）。只在内存里：它服务的是「这一轮跑得完」，
    /// 进程重启后模型自己会按需重建；会话历史里另有工具卡可追。</summary>
    private readonly ConcurrentDictionary<int, List<TodoItem>> _todos = new();
    /// <summary>每个会话的接口用量累计：0=输入 1=输出 2=命中缓存 3=调用次数。界面底部那行 token 用量用它。</summary>
    private readonly Dictionary<int, long[]> _usage = new();
    /// <summary>每个会话当前工具调用走哪条通道：native（原生 function calling）/ text（文本 JSON 协议）。</summary>
    private readonly Dictionary<int, string> _toolChannel = new();
    /// <summary>走文本协议的原因（原生被拒 / 本机模型 / 没声明工具），显示在角标的悬停提示里。</summary>
    private readonly Dictionary<int, string> _toolChannelWhy = new();
    private int _counterSid = 900001;
    /// <summary>已启用的 .dslt 自定义工具（由 Kernel 在启动/安装后灌进来）。</summary>
    private List<CustomTool> _customTools = new();
    /// <summary>最近一条用户输入：某些提示词片段（如扩展格式规范）要按用户意图决定是否注入。</summary>
    private string _lastUserInput = "";
    /// <summary>还能保持几轮「扩展格式规范」注入（用户连续做扩展时不会中途丢上下文）。</summary>
    private int _extHoldTurns;
    public void SetCustomTools(List<CustomTool> list) => _customTools = list ?? new();

    // 下面这几个「本轮临时状态」都走 AsyncLocal：
    // Router 会把任务并行派给多个 Worker，它们跑在同一个 Agent 实例上。普通字段会被别的会话
    // 覆盖 —— 表现是 A 的工具卡片显示 B 的输出、B 的回答里插进 A 刚生成的图片。
    private readonly AsyncLocal<string?> _lastImageSlot = new();
    private readonly AsyncLocal<string?> _lastVideoSlot = new();
    private readonly AsyncLocal<bool> _chatToolSlot = new();

    private string? _lastImagePath
    {
        get => _lastImageSlot.Value;
        set => _lastImageSlot.Value = value;
    }

    private string? _lastVideoPath
    {
        get => _lastVideoSlot.Value;
        set => _lastVideoSlot.Value = value;
    }

    // 「本次工具输出全文」和「当前第几轮」同理。
    private readonly AsyncLocal<string?> _lastToolFullSlot = new();
    private readonly AsyncLocal<int> _traceTurnSlot = new();

    private string? _lastToolFull
    {
        get => _lastToolFullSlot.Value;
        set => _lastToolFullSlot.Value = value;
    }

    /// <summary>本会话已经「读取文件」看过的路径（规范化绝对路径）。写入已存在的文件前必须先读过，
    /// 否则就是这个文件被盲改 —— 模型不知道原文有几行，一覆盖就把别人的东西抹了。</summary>
    private readonly Dictionary<int, HashSet<string>> _readPaths = new();
    /// <summary>字典本身也要加锁：只锁内层 HashSet 不够 —— 并行 Worker 同时往里加新会话时，
    /// Dictionary 的扩容不是线程安全的（可能抛异常，也可能读到错乱的桶）。</summary>
    private readonly object _readGate = new();
    /// <summary>当前跑的是第几轮（轨迹里标 turn，方便把一行行事件串成一次运行）。</summary>
    private int _traceTurn
    {
        get => _traceTurnSlot.Value;
        set => _traceTurnSlot.Value = value;
    }
    /// <summary>chat 模式下这一轮是否允许调用「网络搜索 / 深度研究」（用户消息带搜索/研究意图时开启）。</summary>
    private bool _chatToolMode
    {
        get => _chatToolSlot.Value;
        set => _chatToolSlot.Value = value;
    }
    private SemaphoreSlim? _callGate;

    /// <summary>后端：auto（已配置 API 则走 API，否则 Ollama）/ api / llm / local。</summary>
    public string Backend { get; set; } = "auto";

    /// <summary>这一轮实际用到的引擎：api / ollama / local。用它标注回答来源，别再让「换成小模型」这件事无声发生。</summary>
    public string ReplyEngine { get; private set; } = "api";

    /// <summary>这一轮实际应答的模型名（界面显示在回答下方）。</summary>
    public string LastModel { get; private set; } = "";

    /// <summary>模型 + 引擎的标记：cloud 只看模型名，本机补一个「本机」，本地自训练直接写死。</summary>
    public string ModelTag => string.IsNullOrWhiteSpace(LastModel) ? ""
        : ReplyEngine == "ollama" ? LastModel + "（本机）"
        : LastModel;

    /// <summary>模型没读进当前对话、只回了一句开场白（这一轮结果已丢弃）。网关降级和本机小模型都会这样。</summary>
    public bool ContextLost { get; private set; }

    /// <summary>已经提醒过「你正在用本机模型」的会话，每个会话只提醒一次，免得每轮都刷。</summary>
    private readonly ConcurrentDictionary<int, byte> _localNoticed = new();

    /// <summary>运行模式：chat（纯聊天，禁用工具）/ work（工作，执行命令需确认）/ boom（爆破，全自动）。</summary>
    public string RunMode { get; set; } = "work";

    /// <summary>初始提示词（来自 data\AGENT.md）：所有对话共享，会话里不可改，只能在设置里改。</summary>
    public string CustomPrompt { get; set; } = "";

    /// <summary>是否启用网络搜索 / 深度研究工具（界面上的开关控制）。</summary>
    public bool WebSearchEnabled { get; set; } = true;

    /// <summary>是否启用真·流式输出（逐 token 实时显示）。</summary>
    public bool Streaming { get; set; } = true;

    /// <summary>界面不需要逐字输出时用的空回调：请求照样走流式（上游才会给上下文缓存），只是不往外推。</summary>
    private static readonly Action<string> NoopDelta = _ => { };


    /// <summary>Blender 可执行文件路径（只作探测提示；真正的连接状态在 Blender 连接器里）。</summary>
    public string BlenderPath { get; set; } = "";

    /// <summary>「GitHub」工具的执行器（由内核注入）：参数是 (操作, 参数 JSON, ct)，返回给模型看的文本。</summary>
    public Func<string, string, CancellationToken, Task<string>>? GitHubRunner;

    /// <summary>「Blender」工具的执行器（由内核注入，属于 Blender 连接器）。 空 = 没连 Blender，工具不出现在可用列表里。</summary>
    public Func<string, string, CancellationToken, Task<string>>? BlenderRunner;

    /// <summary>当前模型的上下文窗口（token）。内核按模型名推断（或用户手填）后写进来， 自动压缩的阈值就按它算 —— 窗口估小了会压缩得太频繁，估大了会先撞爆再压。</summary>
    public int ContextWindow { get; set; } = 128000;

    /// <summary>历史消息占到窗口多少比例就自动压缩（0.9 = 90%）。</summary>
    public double CompactAt { get; set; } = 0.9;

    /// <summary>自动压缩完成：(会话 id、给用户看的说明、压缩前 token、压缩后 token)。</summary>
    public event Action<int, string, long, long>? ContextCompacted;

    /// <summary>任务清单有变化：(会话 id、最新清单)。界面拿它在输入框上方画进度面板。</summary>
    public event Action<int, IReadOnlyList<TodoItem>>? TodoChanged;
    /// <summary>设计稿产出了新版本（界面据此刷新设计稿面板）。</summary>
    public event Action<int, DesignRecord>? DesignAdded;

    /// <summary>AI 摆好了工作流节点（界面据此刷新画布）。</summary>
    public event Action<int, WorkflowDoc>? WorkflowBuilt;

    /// <summary>这个会话当前打开的工作流 id（由外壳提供，没打开过就返回最近一份）。</summary>
    public Func<int, string?>? ActiveWorkflowId { get; set; }

    /// <summary>工作流的运行 / 导出交给外壳（这里不直接碰内核）。</summary>
    public Func<int, string, string, Task<string>>? WorkflowAction { get; set; }

    /// <summary>取某个会话当前的任务清单（没有就返回空表）。</summary>
    public IReadOnlyList<TodoItem> TodoOf(int sid)
        => _todos.TryGetValue(sid, out var list) ? list : Array.Empty<TodoItem>();

    /// <summary>极速模式：用更短的提示词与更小的输出预算换取响应速度。</summary>
    public bool FastMode { get; set; } = false;

    /// <summary>同一时刻允许的最大并发 LLM 调用数（0=不限制）。集群并行时用于避免触发 API 429 限流。</summary>
    public int MaxConcurrentCalls { get; set; }

    /// <summary>追加到系统提示词末尾的附加说明（如集群的 boom 权限与工作区约定）。</summary>
    public string ExtraPrompt { get; set; } = "";

    /// <summary>已安装技能（用户提到技能名时，把对应 SKILL.md 说明注入系统提示词）。</summary>
    public List<SkillInfo> Skills { get; set; } = new();

    /// <summary>deepsleep 知识库条目（内置 + 用户自建）。只在非极速模式的决策阶段注入目录索引， 细节由「查知识库」工具按需取回。</summary>
    public List<KnowledgeBase.Entry> Knowledge { get; set; } = new();

    /// <summary>长期记忆（跨会话）：内容会注入系统提示词，模型可用「记住/删除记忆」工具维护。</summary>
    public MemoryStore Memory { get; set; } = new("");

    /// <summary>文心助手通道（后台浏览器驱动百度文心，不用 Key）。由 Kernel 注入；为空时这个工具会明说不可用。</summary>
    public WenxinBridge? Wenxin { get; set; }

    /// <summary>本机 AI 程序列表（豆包 CLI 等）。由 Kernel 注入；为空时「本机 AI」工具会明说没配。</summary>
    public List<LocalAgentCfg> LocalAgents { get; set; } = new();

    /// <summary>文件检查点（覆盖/新建文件前留一份原样，可退回）。由 Kernel 注入；
    /// 为空时仍能用「读取文件」，只是不留快照、不拦盲写 —— 命令行 / 测试宿主不必配。</summary>
    public CheckpointStore? Checkpoints { get; set; }

    /// <summary>运行轨迹（每次工具调用、每次模型调用追加一行 JSONL）。为空时不记。</summary>
    public TraceStore? Traces { get; set; }

    /// <summary>自动记忆：从用户话里提取重要事实/偏好自动写入长期记忆（集群设为 false 避免污染）。</summary>
    public bool AutoRemember { get; set; } = true;

    /// <summary>主模型是否为多模态：开启后图片直接发送给主模型，不再调用「看图」工具。</summary>
    public bool MultimodalMain { get; set; } = false;

    /// <summary>work 模式执行命令/脚本前触发确认（参数：会话 id、命令详情；返回 true 才执行）。</summary>
    public event Func<int, string, Task<bool>>? ConfirmRequested;

    /// <summary>参数：会话、能力类别、操作详情、取消令牌；未接入确认时拒绝受限操作。</summary>
    public event Func<int, string, string, CancellationToken, Task<bool>>? CapabilityConfirmRequested;

    public const string CapabilityRead = "file.read";
    public const string CapabilityWrite = "file.write";
    public const string CapabilityOpen = "file.open";
    public const string CapabilityCommand = "command.execute";
    public const string CapabilityComputer = "computer.control";

    /// <summary>产生新消息时触发（UI 订阅，追加到对应会话的对话列表）。参数：会话 id、消息。</summary>
    public event Action<int, AgentMessage>? MessageAdded;

    /// <summary>技能被自动匹配 / 补救启用时触发（参数：会话 id、技能名、触发方式）， 用于 UI 显示技能调用链。</summary>
    public event Action<int, string, string>? SkillUsed;

    /// <summary>流式增量内容（参数：会话 id、增量文本），用于真·流式输出。</summary>
    public event Action<int, string>? DeltaAdded;

    /// <summary>工具开始执行时触发（参数：会话 id、工具名），UI 显示「正在…」状态。</summary>
    public event Action<int, string>? ToolStarted;

    /// <summary>模型吐出的思考 / 推理内容（会话 id, 思考全文）。界面把它折叠在正文上方展示， 绝不混进正文 —— 以前 Responses 接口的英文思考会被当答案拼进去。</summary>
    public event Action<int, string>? ReasoningAdded;

    /// <summary>思考内容的流式版本（会话 id, 累积到当前的思考全文）。 和 的区别：那个只在整轮结束时抛一次，这个边生成边抛。</summary>
    public event Action<int, string>? ReasoningStreaming;

    /// <summary>工具调用参数正在生成（会话 id, 已准备的字数）。文本 JSON 协议下这段原本完全静默。</summary>
    public event Action<int, int>? ToolPreparing;

    /// <summary>临时状态提示（会话 id, 文案），例如「模型 30 秒无响应，已暂停并自动恢复（1/3）」。</summary>
    public event Action<int, string>? StatusNote;

    /// <summary>引导消息被并入会话历史时触发（sid, 文本），供界面显示一条气泡。</summary>
    public event Action<int, string>? GuidanceInjected;

    /// <summary>接口用量快照：本轮 + 本会话累计 + 工具调用通道（原生 / 文本 JSON）。每调一次模型推一次。</summary>
    public sealed record UsageSnapshot(
        int Prompt, int Completion, int Cached, long TotalPrompt, long TotalCompletion, long TotalCached,
        int Calls, bool Reported, string Channel, string ChannelWhy);

    /// <summary>用量变化（会话 id, 快照）。界面底部据此显示 token 用量与工具通道。</summary>
    public event Action<int, UsageSnapshot>? UsageChanged;

    /// <summary>取某个会话的当前用量（切换会话时界面直接问它，不用等下一次调用）。</summary>
    public UsageSnapshot UsageFor(int sid)
    {
        long[] t;
        lock (_usage)
            t = _usage.TryGetValue(sid, out var v) ? (long[])v.Clone() : new long[4];
        lock (_toolChannel)
            return new UsageSnapshot(_api.LastPromptTokens, _api.LastCompletionTokens, _api.LastCachedTokens,
                t[0], t[1], t[2], (int)t[3], _api.UsageReported,
                _toolChannel.TryGetValue(sid, out var ch) ? ch : "",
                _toolChannelWhy.TryGetValue(sid, out var why) ? why : "");
    }

    /// <summary>把这一轮拿到的 usage 记进会话累计（网关没给就只更新通道，不编数字）。</summary>
    private void RecordApiUsage(int sid)
    {
        if (_api.UsageReported)
            lock (_usage)
            {
                if (!_usage.TryGetValue(sid, out var t)) { t = new long[4]; _usage[sid] = t; }
                t[0] += _api.LastPromptTokens;
                t[1] += _api.LastCompletionTokens;
                t[2] += _api.LastCachedTokens;
                t[3]++;
            }
        // 接口这次真的把 tools 拒了：通道立刻改成文本协议，别让角标还写着「原生」
        if (!_api.NativeToolsAllowed && _toolChannel.TryGetValue(sid, out var cur) && cur == "native")
            SetToolChannel(sid, "text", _api.NativeToolsWhy);
        UsageChanged?.Invoke(sid, UsageFor(sid));
    }

    /// <summary>记录工具调用通道（界面底部角标）。</summary>
    private void SetToolChannel(int sid, string channel, string why)
    {
        bool changed;
        lock (_toolChannel)
        {
            changed = !_toolChannel.TryGetValue(sid, out var old) || old != channel ||
                      !_toolChannelWhy.TryGetValue(sid, out var ow) || ow != (why ?? "");
            _toolChannel[sid] = channel;
            _toolChannelWhy[sid] = why ?? "";
        }
        if (changed) UsageChanged?.Invoke(sid, UsageFor(sid));
    }

    private readonly AsyncLocal<int> _sessionContext = new();
    private int _currentSid { get => _sessionContext.Value; set => _sessionContext.Value = value; }

    // ── 会话模式（普通 / 多模态设计）──────────────────────────────────────────
    // 模式是会话属性：同一个 Agent 实例下，A 对话在设计、B 对话在普通对话，互不影响。
    // 用字典存「谁是什么模式」，用 AsyncLocal 把当前这一轮的模式带进异步流程。
    private readonly Dictionary<int, string> _convModes = new();
    private readonly AsyncLocal<string> _modeContext = new();

    /// <summary>给某个会话设置模式（normal / design）。由 Kernel 在新建、切换、改模式时调用。</summary>
    public void SetConvMode(int sid, string mode)
    {
        string m = string.Equals(mode, "design", StringComparison.OrdinalIgnoreCase) ? "design" : "normal";
        lock (_convModes) _convModes[sid] = m;
    }

    /// <summary>这个会话是不是多模态设计模式。</summary>
    public bool IsDesignMode(int sid)
    {
        lock (_convModes) return _convModes.TryGetValue(sid, out var m) && m == "design";
    }

    /// <summary>当前异步流程所属会话的模式（提示词、工具集都按它分叉）。</summary>
    private string CurrentMode => _modeContext.Value ?? "normal";
    private bool InDesignMode => CurrentMode == "design";

    /// <summary>模型调用的串行闸门：ApiClient 的中间状态是共享的，两个对话并发调会互相覆盖。</summary>
    private readonly SemaphoreSlim _llmGate = new(1, 1);

    /// <summary>
    /// 本轮模型发起的原生工具调用快照，按会话存。
    /// 以前用 AsyncLocal：但快照是在子方法（CallOnceCoreAsync）里写的，
    /// 父方法（RunLoopAsync）拿到的是另一份 ExecutionContext，读回来永远是空的 ——
    /// 表现就是「模型明明发了工具调用，界面却提示服务器繁忙」。
    /// </summary>
    private readonly ConcurrentDictionary<int, List<ApiToolCall>> _nativeCallsBySid = new();

    /// <summary>
    /// 同一会话里「同名 + 同参数」工具的连续调用计数。
    /// 模型偶尔会卡在一条调用上反复重发（没读到上一次结果），不拦就会一直烧额度和轮次；
    /// 连续第 3 次直接回一句「别重复了」，逼它收尾。
    /// </summary>
    private readonly Dictionary<int, (string Sig, int Count)> _toolRepeat = new();

    public Agent(Engine counter) => _counter = counter;

    /// <summary>
    /// 提示词与工具描述的语言：zh（默认）/ en。跟着 AppConfig.Language 走。
    /// 只影响"模型看到什么"，不影响内部工具名（那些是中文常量，改了全盘对不上）。
    /// </summary>
    public string Language { get; private set; } = "zh";

    /// <summary>是否走英文提示词。</summary>
    private bool En => Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    public void ApplyConfig(AppConfig cfg)
    {
        Language = string.IsNullOrWhiteSpace(cfg.Language) ? "zh" : cfg.Language.Trim().ToLowerInvariant();

        // 内置免费 Key（网页版同一把）：用户没填自己的 Key、且地址是智谱时自动接上。
        // 只在智谱地址上用 —— 绝不能把这把共用 Key 发到别家平台。
        string freeK = cfg.UseFreeKey ? FreeKey.Value : "";
        bool chatFree = FreeKey.Applies(cfg.UseFreeKey, cfg.ApiKey, cfg.ApiUrl);
        bool imgFree = FreeKey.Applies(cfg.UseFreeKey, cfg.ImageApiKey, cfg.ImageApiUrl);
        bool visFree = FreeKey.Applies(cfg.UseFreeKey, cfg.VisionApiKey, cfg.VisionApiUrl);

        _api.Url = cfg.ApiUrl;
        // 用免费 Key 时顺手把「从没改过的默认模型」换成免费矩阵里的那个 ——
        // 免费额度只覆盖 GLM-4.7-Flash 这一档，仍按老的默认模型发会直接报无权限。
        _api.Model = chatFree && (string.IsNullOrWhiteSpace(cfg.ApiModel) || cfg.ApiModel == "glm-4-flash-250414")
            ? FreeKey.ChatModel : cfg.ApiModel;
        _api.ApiKey = chatFree ? freeK : cfg.ApiKey;
        _api.Format = cfg.ApiFormat;
        _api.ExtraBody = cfg.ExtraBody ?? "";
        _api.Thinking = cfg.ApiThinking;
        _api.ReasoningEffort = cfg.ReasoningEffort;
        BlenderPath = cfg.BlenderPath ?? "";
        _counterLlm.Url = cfg.CounterApiUrl;
        _counterLlm.ApiKey = cfg.CounterApiKey;
        _counterLlm.Model = cfg.CounterModel;
        _ollama.BaseUrl = cfg.OllamaUrl;
        _ollama.Model = cfg.OllamaModel;
        // 接口地址可自定义；留空就回到默认（智谱），避免用户清空输入框后一发请求就报地址为空
        _image.Url = string.IsNullOrWhiteSpace(cfg.ImageApiUrl)
            ? "https://open.bigmodel.cn/api/paas/v4/images/generations" : cfg.ImageApiUrl.Trim();
        _image.ApiKey = imgFree ? freeK : cfg.ImageApiKey;
        _image.Model = cfg.ImageModel;
        _image.SaveDir = string.IsNullOrWhiteSpace(DataDir)
            ? ""
            : System.IO.Path.Combine(DataDir, "images");
        // 视频：Key 留空就复用图像那套（同属智谱，不用为同一个 Key 填两遍）；
        // 地址不能跟着图像走（那个是 images/generations），留空只用视频自己的默认地址。
        _video.Url = string.IsNullOrWhiteSpace(cfg.VideoApiUrl)
            ? "https://open.bigmodel.cn/api/paas/v4/videos/generations" : cfg.VideoApiUrl.Trim();
        // 视频 Key：自己的视频 Key → 自己的图像 Key → 空。不用内置免费 Key，视频接口对它没额度。
        _video.ApiKey = !string.IsNullOrWhiteSpace(cfg.VideoApiKey) ? cfg.VideoApiKey.Trim()
                      : !string.IsNullOrWhiteSpace(cfg.ImageApiKey) ? cfg.ImageApiKey.Trim()
                      : "";
        _video.PollUrlTemplate = cfg.VideoPollUrl ?? "";
        _video.Model = string.IsNullOrWhiteSpace(cfg.VideoModel) ? "cogvideox-flash" : cfg.VideoModel;
        _video.SaveDir = string.IsNullOrWhiteSpace(DataDir)
            ? ""
            : System.IO.Path.Combine(DataDir, "videos");
        _vision.Url = string.IsNullOrWhiteSpace(cfg.VisionApiUrl)
            ? "https://open.bigmodel.cn/api/paas/v4/chat/completions" : cfg.VisionApiUrl.Trim();
        _vision.ApiKey = visFree ? freeK : cfg.VisionApiKey;
        _vision.Model = cfg.VisionModel;

        // 语音：地址留空 = 没配（不合成，也不花钱）。DeepSeek 登录后由 Kernel 填成 /tools/tts。
        _tts.Url = string.IsNullOrWhiteSpace(cfg.TtsApiUrl) ? "" : cfg.TtsApiUrl.Trim();
        _tts.ApiKey = string.IsNullOrWhiteSpace(cfg.TtsApiKey) ? cfg.ApiKey : cfg.TtsApiKey.Trim();
        _tts.Model = cfg.TtsModel ?? "";
        _tts.SaveDir = string.IsNullOrWhiteSpace(DataDir)
            ? ""
            : System.IO.Path.Combine(DataDir, "voice");
        VoiceMuted = cfg.VoiceMuted;
        VoiceAuto = cfg.VoiceAuto;

        // 语音识别：地址留空 = 没配（麦克风输入会直接说「没配」）
        _asr.Url = string.IsNullOrWhiteSpace(cfg.AsrApiUrl) ? "" : cfg.AsrApiUrl.Trim();
        _asr.ApiKey = string.IsNullOrWhiteSpace(cfg.AsrApiKey) ? cfg.ApiKey : cfg.AsrApiKey.Trim();
        _asr.Model = cfg.AsrModel ?? "";
    }

    /// <summary>静音：完全不合成语音（流式朗读和「生成语音」工具都停），顶栏喇叭一键切换。</summary>
    public bool VoiceMuted { get; set; }
    /// <summary>流式朗读：正文一边流出来一边按句合成。</summary>
    public bool VoiceAuto { get; set; } = true;

    /// <summary>应用数据目录（图片保存到其下 images 子目录）。</summary>
    public string DataDir { get; set; } = "";

    /// <summary>诊断日志（写入 data\agent.log），用于排查流式/后端问题。</summary>
    private void Log(string msg)
    {
        try
        {
            if (string.IsNullOrEmpty(DataDir)) return;
            File.AppendAllText(Path.Combine(DataDir, "agent.log"),
                $"[{DateTime.Now:HH:mm:ss}] {msg}\n");
        }
        catch { /* 日志失败不影响运行 */ }
    }

    public bool ApiConfigured => _api.Configured;

    public void NewSession(int sid)
    {
        _sessions[sid] = new List<AgentMessage>();
        _archives[sid] = new List<AgentMessage>();
    }

    /// <summary>
    /// 告诉请求层「现在说的是哪个会话」：官方网关按它算未登录额度（5 个会话 × 每会话 10 条）。
    /// 不设的话所有请求都会落进同一个桶，用户开第二个会话就被挡住。
    /// </summary>
    public void SetConvTag(string tag) => _api.ConvTag = tag;

    /// <summary>恢复完整历史，归档消息不重复送入活跃上下文。</summary>
    public void RestoreSession(int sid, IEnumerable<AgentMessage> messages)
    {
        var list = messages.Where(m => m != null).ToList();
        _archives[sid] = list.Where(m => m.Archived).ToList();
        _sessions[sid] = list.Where(m => !m.Archived).ToList();
    }

    /// <summary>向会话追加一条历史（断点标记用）。</summary>
    public void AppendHistory(int sid, AgentMessage m)
    {
        if (!_sessions.TryGetValue(sid, out var history)) return;
        history.Add(m);
    }

    /// <summary>导出全部会话快照（供持久化）。</summary>
    public IEnumerable<KeyValuePair<int, List<AgentMessage>>> SnapshotSessions()
    {
        foreach (var kv in _sessions)
        {
            var messages = _archives.TryGetValue(kv.Key, out var archive)
                ? archive.Concat(kv.Value).ToList() : kv.Value.ToList();
            yield return new KeyValuePair<int, List<AgentMessage>>(kv.Key, messages);
        }
    }

    public void ResetSession(int sid)
    {
        if (_sessions.TryGetValue(sid, out var history)) history.Clear();
        _archives.TryRemove(sid, out _);
        if (_todos.TryRemove(sid, out _)) TodoChanged?.Invoke(sid, Array.Empty<TodoItem>());
    }

    /// <summary>截断到最后一个用户消息之后：清掉被中止轮的残留（assistant/tool 尾巴），保留历史对话。</summary>
    public void TruncateToLastUser(int sid)
    {
        if (!_sessions.TryGetValue(sid, out var history) || history.Count == 0) return;
        int lastUser = history.FindLastIndex(m => m.Role == "user");
        if (lastUser >= 0) history.RemoveRange(lastUser + 1, history.Count - lastUser - 1);
    }

    /// <summary>从会话历史中删除一条指定消息（界面删除消息时同步上下文）。</summary>
    public void RemoveMessage(int sid, string role, string content)
    {
        if (!_sessions.TryGetValue(sid, out var history)) return;
        int idx = history.FindIndex(m => m.Role == role && m.Content == content);
        if (idx >= 0) history.RemoveAt(idx);
    }

    /// <summary>向会话注入一条用户侧上下文（上传文件等，不重复显示）。</summary>
    public void InjectContext(int sid, string text)
    {
        if (!_sessions.TryGetValue(sid, out var history)) return;
        history.Add(new AgentMessage { Role = "user", Content = text });
    }

    /// <summary>
    /// 引导会话：把用户的话排进「下一轮开头」注入，不打断当前正在跑的这一轮。
    /// 用队列而不是直接改 history —— AI 这边可能正 foreach 着 history 构造模型消息，
    /// 跨线程 Add 会抛「集合已修改」。排进去的消息在下一 turn 由 DrainGuidance 取走。
    /// </summary>
    public int EnqueueGuidance(int sid, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var list = _guidance.GetOrAdd(sid, _ => new List<GuideItem>());
        lock (_guideGate)
        {
            var it = new GuideItem { Id = ++_guideSeq, Text = text.Trim() };
            list.Add(it);
            return it.Id;
        }
    }

    /// <summary>本会话排队中的引导条数（界面显示"还有 N 条引导待处理"）。</summary>
    public int PendingGuidanceCount(int sid)
    {
        if (!_guidance.TryGetValue(sid, out var list)) return 0;
        lock (_guideGate) return list.Count;
    }

    /// <summary>当前还没被采纳的引导（界面拿来画排队条）。</summary>
    public List<(int Id, string Text)> PendingGuidance(int sid)
    {
        var result = new List<(int, string)>();
        if (!_guidance.TryGetValue(sid, out var list)) return result;
        lock (_guideGate)
        {
            foreach (var it in list) result.Add((it.Id, it.Text));
        }
        return result;
    }

    /// <summary>删掉一条还没被采纳的引导（界面点「删除」）。</summary>
    public bool RemoveGuidance(int sid, int id)
    {
        if (!_guidance.TryGetValue(sid, out var list)) return false;
        lock (_guideGate) return list.RemoveAll(x => x.Id == id) > 0;
    }

    /// <summary>清空引导队列。</summary>
    public void ClearGuidance(int sid)
    {
        if (!_guidance.TryGetValue(sid, out var list)) return;
        lock (_guideGate) list.Clear();
    }

    /// <summary>在每个 turn 开头调用：把排队的引导并进历史，让模型这一轮就能看到。</summary>
    private void DrainGuidance(int sid, List<AgentMessage> history)
    {
        if (!_guidance.TryGetValue(sid, out var list)) return;
        List<GuideItem> take;
        lock (_guideGate)
        {
            if (list.Count == 0) return;
            take = new List<GuideItem>(list);
            list.Clear();
        }
        foreach (var it in take)
        {
            var msg = new AgentMessage { Role = "user", Content = "【用户引导｜继续当前任务时采纳】" + it.Text };
            history.Add(msg);
            MessageAdded?.Invoke(sid, msg);
            GuidanceInjected?.Invoke(sid, it.Text);
        }
    }

    /// <summary>一句话指挥：让指挥官模型把目标拆解成子任务，返回 JSON 计划文本（给了名册就优先复用老成员）。</summary>
    public async Task<string> PlanAsync(string instruction, string? feedback = null, string? roster = null)
    {
        string system =
            "你是 Agent 集群的指挥官。用户用一句话给出目标，你把目标拆成 1~10 个能并行执行的子任务。" +
            "只输出严格 JSON 数组，不要任何其他文字或代码块：" +
            "[{\"角色\":\"名称\",\"任务\":\"具体任务\",\"复用\":true},...]。" +
            "拆解原则：活小就少派人（1~2 个就够），活大才多派人；严禁为了凑数把不相干的角色都拉上；" +
            "每个子任务都要具体、可执行。";
        if (!string.IsNullOrWhiteSpace(roster))
            system += "\n\n这个集群的名册是整场对话共享的，能复用就复用（复用成员会保留它之前的工作记忆），别重复造人：\n" +
                      roster +
                      "\n规则：① 确实缺角色才新增；② 复用名册里的某位成员时，「角色」就写它的名字并加 \"复用\":true" +
                      "（也可以写 \"成员\":\"名字\"明确指定）；③ 本轮用不上的成员不要列进来，他们待命就行。";
        string content = instruction;
        if (!string.IsNullOrWhiteSpace(feedback))
            content += "\n\n" + feedback;
        var msgs = new List<(string Role, string Content)>
        {
            ("user", content.StartsWith("IMG|", StringComparison.Ordinal) ? " " + content : content),
        };
        try
        {
            if (Backend == "api" || (Backend == "auto" && _api.Configured))
                return await _api.ChatStreamAsync(system, msgs) ?? "";   // 同样走流式，只为拿上游缓存
            return await _ollama.ChatAsync(system, msgs) ?? "";
        }
        catch { return ""; }
    }

    /// <summary>最近一次运行是否被用户停止（用于界面切换"恢复"状态）。</summary>
    public bool LastRunStopped { get; private set; }

    /// <summary>最近一次调用为了「服务器繁忙」自动重试了几次（界面报错时用来说清「不是没试过」）。</summary>
    public int LastBusyRetries => _lastBusyRetries;
    private int _lastBusyRetries;

    /// <summary>跑一轮智能体：多轮工具调用，直到模型给出最终回答（支持中途停止/断点恢复）。</summary>
    public async Task<string> RunAsync(int sid, string userText, CancellationToken ct = default)
    {
        // 先把模式钉在这一轮异步流程上：后面所有提示词/工具判定都读 CurrentMode
        lock (_convModes) _modeContext.Value = _convModes.TryGetValue(sid, out var md) ? md : "normal";
        if (!_sessions.TryGetValue(sid, out var history))
        {
            history = new List<AgentMessage>();
            _sessions[sid] = history;
        }
        history.Add(new AgentMessage { Role = "user", Content = userText });
        _lastUserInput = userText;              // 给「要不要灌扩展格式规范」判断用
        // 上一轮的任务清单全部打完了 → 新的一句话是新任务，面板该收起来；
        // 没打完就留着（用户说「继续」时模型能接着往下走，不用重建清单）。
        if (_todos.TryGetValue(sid, out var prevTodos) && prevTodos.Count > 0 && prevTodos.All(t => t.IsDone))
        {
            _todos.TryRemove(sid, out _);
            TodoChanged?.Invoke(sid, Array.Empty<TodoItem>());
        }
        // 做扩展往往要连着好几轮（写清单 → 写脚本 → 打包 → 修 bug），
        // 只在首轮匹配但下一轮说「继续」就没规范了，模型容易把字段写歪。
        if (WantsExtension(userText)) _extHoldTurns = 6;
        else if (_extHoldTurns > 0) _extHoldTurns--;
        MessageAdded?.Invoke(sid, history[^1]);
        if (AutoRemember) AutoRememberFromUser(userText);
        return await RunLoopAsync(sid, history, ct);
    }

    /// <summary>把长文本压缩成单行（去 Markdown 标记、折叠空白、限长）。</summary>
    private static string Compact(string s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = MarkdownRenderer.ToPlainText(s);
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>强制记忆：自动从用户话里提取「我叫/我喜欢/我不喜欢/我习惯/记住/以后都」等关键事实， 写入长期记忆（去重、限量），让 AI 跨会话记住用户，不依赖模型自觉。</summary>
    private void AutoRememberFromUser(string userText)
    {
        if (Memory == null || string.IsNullOrWhiteSpace(userText) || userText.Length > 500) return;
        var facts = new List<string>();
        void Add(string label, Match m, int take = 60)
        {
            string v = m.Groups[1].Value.Trim().Trim('，', '。', ',', '.', '！', '!', '？', '?', '：', ':');
            if (v.Length >= 2 && v.Length <= take)
            {
                string f = $"{label}{v}";
                if (!facts.Contains(f)) facts.Add(f);
            }
        }
        foreach (Match m in Regex.Matches(userText, @"记住[:：]?\s*(.{2,120})"))
            Add("记住：", m, 120);
        foreach (Match m in Regex.Matches(userText, @"(?:我叫|我的名字叫|名字是)\s*([\u4e00-\u9fffA-Za-z0-9_]{2,20})"))
            Add("用户名字：", m, 20);
        foreach (Match m in Regex.Matches(userText, @"我是([\u4e00-\u9fffA-Za-z0-9_]{2,20})(?:的)?(?:人|师|员|生|主|作者|老板|经理|总监|工程师|up主|UP主)"))
            Add("用户身份：", m, 20);
        foreach (Match m in Regex.Matches(userText, @"我(?:比较|最)?喜欢(.{2,60}?)(?:[，。！!？?；;]|$)"))
            Add("用户喜欢：", m, 60);
        foreach (Match m in Regex.Matches(userText, @"我(?:比较|最)?不喜欢(.{2,60}?)(?:[，。！!？?；;]|$)"))
            Add("用户不喜欢：", m, 60);
        foreach (Match m in Regex.Matches(userText, @"我习惯(.{2,60}?)(?:[，。！!？?；;]|$)"))
            Add("用户习惯：", m, 60);
        foreach (Match m in Regex.Matches(userText, @"(?:以后都|每次都)(.{2,60}?)(?:[。！!？?]|$)"))
        {
            string v = m.Groups[1].Value.Trim().Trim('，', '。', ',', '.', '！', '!', '？', '?');
            if (v.Length >= 2 && v.Length <= 60 && !v.StartsWith("帮我", StringComparison.Ordinal) && !v.StartsWith("不要", StringComparison.Ordinal))
                facts.Add("用户要求：" + v);
        }
        if (facts.Count == 0) return;
        int added = 0;
        foreach (string f in facts)
        {
            if (added >= 3) break;
            if (Memory.Entries.Any(e => e.Contains(f, StringComparison.Ordinal))) continue;
            Memory.Add(f);
            added++;
            Log($"自动记忆：{f}");
        }
    }

    /// <summary>从断点恢复：继续已有会话的循环（不重复添加用户消息）。</summary>
    public async Task<string> ResumeAsync(int sid, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sid, out var history))
            return "没有可恢复的会话。";
        return await RunLoopAsync(sid, history, ct);
    }

    /// <summary>重新生成：截断到最后一个用户消息，重跑该轮。</summary>
    public async Task<string> RerunLastAsync(int sid, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sid, out var history) || history.Count == 0)
            return "没有可重新生成的内容。";
        int lastUser = history.FindLastIndex(m => m.Role == "user");
        if (lastUser < 0) return "没有可重新生成的内容。";
        history.RemoveRange(lastUser + 1, history.Count - lastUser - 1);
        return await RunLoopAsync(sid, history, ct);
    }

    private async Task<string> RunLoopAsync(int sid, List<AgentMessage> history, CancellationToken ct)
    {
        _currentSid = sid;
        LastRunStopped = false;
        ContextLost = false;
        var injectedSkills = new HashSet<string>();
        int formatFixes = 0;
        bool searched = false;
        // 勾了「启用本地 Ollama 模型」时，界面上的模型名还是云端那个，用户根本看不出回答是小模型给的。
        // 没填 Key 时也一样：auto 会直接落到本机模型。这两种都要在会话开头明说一次。
        if (_localNoticed.TryAdd(sid, 0))
        {
            if (Backend == "llm" && _api.Configured)
                StatusNote?.Invoke(sid,
                    $"当前由本机模型 {_ollama.Model} 回答（设置里取消「启用本地 Ollama 模型」回到 {_api.Model}）");
            else if (Backend == "auto" && !_api.Configured)
                StatusNote?.Invoke(sid, $"还没有配置云端 API，当前用本机模型 {_ollama.Model} 回答");
        }
        // 搜索 / 研究意图在所有模式下都要认（深度研究不是 chat 模式的专属）
        bool userWantsSearch = history.Any(m => m.Role == "user" &&
            (IsSearchIntent(m.Content) || WantsResearch(m.Content)));
        // 所有模式走相同决策通道，能力分类在执行入口限制本地操作。
        bool useDecision = true;
        for (int turn = 0; turn < MaxTurns; turn++)
        {
            if (ct.IsCancellationRequested)
            {
                LastRunStopped = true;
                return "（已停止）";
            }

            // 引导会话：把用户在运行中发来的引导并进历史。放在 turn 开头，
            // 模型下一次调用就能看到；不取消 CancellationToken，所以当前任务不被打断。
            DrainGuidance(sid, history);

            // 本地自训练模式（非 chat）：用启发式识别工具指令并直接执行，让模型也能真正干活
            if (Backend == "local" && history.Count > 0 && history[^1].Role == "user" &&
                TryLocalToolCall(history[^1].Content, out string ltool, out JsonElement largs))
            {
                ToolStarted?.Invoke(sid, ltool);
                string lresult = await ExecuteToolAsync(ltool, largs, sid, ct);
                if (ct.IsCancellationRequested)
                {
                    LastRunStopped = true;
                    return "（已停止）";
                }
                if (ltool is ToolSearch or ToolResearch) searched = true;
                history.Add(new AgentMessage { Role = "tool", Content = lresult, Meta = ltool });
                MessageAdded?.Invoke(sid, history[^1]);
                string final = LocalToolSummary(ltool, lresult);
                history.Add(new AgentMessage { Role = "assistant", Content = final });
                MessageAdded?.Invoke(sid, history[^1]);
                return final;
            }

            // 真·流式：逐段接收增量；工具调用/JSON 前缀不流式显示
            var streamBuffer = new StringBuilder();
            bool streamed = false;
            bool suppressToolStream = false;
            Action<string>? sink = null;
            if (Streaming)
            {
                sink = d =>
                {
                    streamBuffer.Append(d);
                    if (suppressToolStream) return;   // 已判定为工具调用，后续全部不显示
                    string t = streamBuffer.ToString();
                    // 疑似工具调用（出现 "tool"键）→ 停止流式显示，交给工具提示
                    if ((t.Contains("\"tool\"", StringComparison.Ordinal) &&
                         (t.Contains('{') || t.Contains('['))) ||
                        t.Contains("DSML", StringComparison.Ordinal) ||
                        t.Contains("invoke name=\"", StringComparison.Ordinal))
                    {
                        suppressToolStream = true;
                        return;
                    }
                    string ts = t.TrimStart();
                    if (ts.StartsWith('{') || ts.StartsWith('[')) return;   // JSON 前缀不显示
                    streamed = true;
                    DeltaAdded?.Invoke(sid, d);
                };
            }
            // 决策阶段：模型只输出 JSON 或「完成」，不流式。
            TryCompact(sid, history);

            _traceTurn = turn;
            _chatToolMode = useDecision && RunMode == "chat";
            _nativeCallsBySid.TryRemove(sid, out _);   // 新一轮：先把上一轮的工具调用快照清掉
            var llmWatch = Stopwatch.StartNew();
            string? reply = useDecision
                ? await CallLlmForDecisionAsync(history, ct, injectedSkills, sink)
                : await CallLlmAsync(history, ct, sink, injectedSkills);
            llmWatch.Stop();
            var flowCalls0 = _nativeCallsBySid.TryGetValue(sid, out var fc0) ? fc0 : null;
            Log($"RunLoop 回复长度={reply?.Length ?? 0} 已流式显示={streamed} 原生调用={flowCalls0?.Count ?? 0}");
            Traces?.Write(sid, turn, "llm", useDecision ? "决策阶段" : "回答阶段", LastModel,
                          llmWatch.ElapsedMilliseconds,
                          !string.IsNullOrWhiteSpace(reply) || (flowCalls0?.Count ?? 0) > 0,
                          reply?.Length ?? 0,
                          _api.LastError ?? "");
            // 原生工具调用：模型可能一口气发好几个，先快照下来（后面还会再调接口，状态会被清空）
            // 用本会话的快照，不读共享的 _api.ToolCalls —— 否则另一个对话的调用会串进来
            var nativeCalls = ReplyEngine == "api" && flowCalls0 is { Count: > 0 }
                ? flowCalls0
                : new List<ApiToolCall>();
            bool hasNativeCalls = nativeCalls.Count > 0;
            if (ct.IsCancellationRequested)
            {
                LastRunStopped = true;
                return "（已停止）";
            }
            if (string.IsNullOrWhiteSpace(reply) && !hasNativeCalls)
            {
                var errs = new List<string>();
                if (_api.EmptyReply) errs.Add($"接口没有返回正文（模型 {_api.Model} · 地址 {_api.Endpoint}）");
                if (!string.IsNullOrWhiteSpace(_api.LastError)) errs.Add($"API：{_api.LastError}（地址 {_api.Endpoint} · 模型 {_api.Model}）");
                if (!string.IsNullOrWhiteSpace(_ollama.LastError)) errs.Add($"Ollama：{_ollama.LastError}");
                // 这些细节只写日志：气泡里塞模型名和地址只会挡住重点，用户要的是「为什么没出话、怎么办」。
                Log("LLM 失败明细：" + (errs.Count > 0 ? string.Join("；", errs) : "（无）"));
                string le = _api.LastError ?? "";
                bool rateLimited = IsRateLimit(le);
                bool emptyReply = _api.EmptyReply;
                bool timedOut = _api.TimeoutHit;
                bool contextLost = ContextLost;
                // 输出预算被思考吃光：推理模型的长对话会先想满 max_tokens，正文一点没剩
                bool starved = _api.LastFinish == "length";
                // 401/403/404 这类是配置写错，用户自己能改；其余「没拿到回复」一律按服务器繁忙说。
                bool misconfigured = le.Contains("401") || le.Contains("403") || le.Contains("404") ||
                                     le.Contains("未配置") || le.Contains("没有权限");
                string advice = contextLost
                    ? (ReplyEngine == "api"
                        ? $"云端模型 {_api.Model} 这次只回了一句开场白，完全没接上文，已经丢掉没有显示。" +
                          "多半是网关把长上下文截掉了，或者排队时降级成了小模型：重发一次通常就好了；连续出现就换一个模型/线路。"
                        : _api.Configured
                        ? $"本机模型 {_ollama.Model} 没读进这段对话，只回了一句开场白，已经丢掉没有显示。" +
                          $"设置里取消「启用本地 Ollama 模型」就能回到 {_api.Model}；要继续用本机模型，先「新对话」把上下文清短再问。"
                        : $"本机模型 {_ollama.Model} 没读进这段对话，只回了一句开场白，已经丢掉没有显示。" +
                          "这段对话对小模型来说太长了，开一个「新对话」再问。")
                    : starved
                    ? $"模型的思考把输出上限吃光了（思考用了 {(_api.LastReasoningTokens >= 0 ? _api.LastReasoningTokens + " token" : "大半预算")}）：" +
                      "自动调大预算重试过一次仍然没留出正文。这段对话太长，开「新对话」把上下文切短；或者在设置里把思考强度调低、换一个不做长思考的模型。"
                    : timedOut
                    ? "服务器繁忙：等太久没等到回复，已经中断。稍后重试；对话太长的话先「新对话」把上下文切短。"
                    : rateLimited
                    ? (LastBusyRetries > 0
                        ? $"服务器繁忙：已在后台自动重试 {LastBusyRetries} 次仍然被限流，先歇一分钟再发；" +
                          "也可以把 AI 助手模式切到「本地（自训练）」/「大模型 1.5B」先顶着。"
                        : "服务器繁忙：当前访问量过大被限流，稍后重试；也可以把 AI 助手模式切到「本地（自训练）」/「大模型 1.5B」先顶着。")
                    : emptyReply
                    ? "服务器繁忙：网关这次没有返回内容，稍后重试。连续出现就换一个模型或线路。"
                    : misconfigured
                    ? "请在设置检查 API 地址/模型名/API Key：OpenAI 兼容地址一般要写到 /chat/completions，模型名要和账号可用模型一致。"
                    : "服务器繁忙：这一轮没有拿到回复，稍后重试。连续出现就在设置里换一个模型或线路。";
                string msg = advice;
                history.Add(new AgentMessage { Role = "assistant", Content = msg });
                MessageAdded?.Invoke(sid, history[^1]);
                return msg;
            }

            // 这一轮要调哪些工具：原生 function calling 优先（可一次多个），其次文本 JSON 协议
            var calls = CollectToolCalls(reply, useDecision, nativeCalls);
            // chat 模式不许的调用直接滤掉（以前是整轮降级成最终回答）
            int blockedCount = 0;
            for (int i = calls.Count - 1; i >= 0; i--)
            {
                if (ToolAllowedInMode(calls[i].Name, calls[i].Args)) continue;
                Log($"chat 模式拦下工具调用「{calls[i].Name}」");
                calls.RemoveAt(i);
                blockedCount++;
            }
            bool isToolCall = calls.Count > 0;
            // 原生调用回来了但一个都拼不完整（名字空/参数坏）：让它重发，别把空回复丢给用户
            if (!isToolCall && hasNativeCalls)
            {
                var bad = new AgentMessage
                {
                    Role = "tool",
                    Meta = "工具调用格式修正中…",
                    Content = "刚才的工具调用没有带上有效的工具名。请重新发起调用（原生 function call），一次可以发多个。",
                };
                history.Add(bad);
                MessageAdded?.Invoke(sid, bad);
                continue;
            }
            var finalCall = calls.FirstOrDefault(c => IsFinalTool(c.Name));
            // 决策阶段判定「不需要工具 / 已完成」→ 进入【生成最终回复】阶段：
            // 工具结果已经在上下文里，这一轮让模型用自然语言回答（流式），决策用的 JSON 不进历史也不进气泡。
            bool decisionDone = useDecision &&
                (finalCall != null || (calls.Count == 0 && blockedCount > 0) || IsNoToolDecision(reply));
            if (decisionDone)
            {
                // 模型若顺手在「完成」调用里写了答案，作为兜底
                string keep = ExtractFinalText(reply ?? "", finalCall?.Args ?? default);
                if (LooksLikeJson(keep)) keep = "";
                isToolCall = false;
                calls.Clear();
                bool prevChatTool = _chatToolMode;
                _chatToolMode = false;              // 这一轮要自然语言，不再要求只输出 JSON
                string? final = await CallLlmFinalAsync(history, ct, sink, injectedSkills);
                _chatToolMode = prevChatTool;
                if (string.IsNullOrWhiteSpace(final)) final = keep;
                if (string.IsNullOrWhiteSpace(final))
                {
                    var errs2 = new List<string>();
                    if (!string.IsNullOrWhiteSpace(_api.LastError))
                        errs2.Add($"API：{_api.LastError}（地址 {_api.Endpoint} · 模型 {_api.Model}）");
                    if (!string.IsNullOrWhiteSpace(_ollama.LastError)) errs2.Add($"Ollama：{_ollama.LastError}");
                    string msg2 = "生成最终回复失败" +
                        (errs2.Count > 0 ? "（" + string.Join("；", errs2) + "）" : "") +
                        "。请在设置检查模型配置。";
                    history.Add(new AgentMessage { Role = "assistant", Content = msg2 });
                    MessageAdded?.Invoke(sid, history[^1]);
                    return msg2;
                }
                reply = final;
            }

            // 工具调用标记（我们的 JSON，或模型自家的 DSML）没解析成功 → 这是格式问题，不能当最终回答
            bool looksLikeToolMarkup = LooksLikeToolAttempt(reply);
            bool malformedCall = useDecision && !isToolCall && !decisionDone && looksLikeToolMarkup;
            // 最终回答里含代码块 → 顺手落盘（保证 LLM 随口给的代码也有对应文件）；chat（纯聊天）模式是「不改动电脑」，不落盘。
            bool codeSaved = false;
            if (!isToolCall && !malformedCall && RunMode != "chat" && !LooksLikeJson(reply))
            {
                string? note = await TrySaveCodeBlockAsync(sid, reply ?? "", history, ct);
                if (note != null)
                {
                    reply = (reply ?? "").TrimEnd() + "\n\n>  " + note;
                    codeSaved = true;
                }
            }

            // 历史里保留模型原始输出（上下文需要），界面只显示 Meta 提示，避免暴露 {JSON}
            // 原生调用的 id / 参数要挂在这条消息上：下一轮工具结果按 tool_call_id 才对得回去
            var nativeForHistory = calls.Where(c => c.Native).Select(c => new ApiToolCall
            {
                Id = c.Id,
                Name = c.NativeName,
                Arguments = c.Args.ValueKind == JsonValueKind.Undefined ? "{}" : c.Args.GetRawText(),
            }).ToList();
            var assistantMsg = new AgentMessage
            {
                Role = "assistant",
                Content = reply ?? "",
                Meta = isToolCall
                    ? $"调用了工具「{string.Join("、", calls.Select(c => c.Name))}」"
                    : malformedCall ? "工具调用格式修正中…" : "",
                // 模型在工具调用前写的那句人话（"我先看看这个文件…"）要显示出来 ——
                // 以前界面把整条带 "调用了工具"的消息直接丢弃，用户只看得到工具卡片。
                Say = isToolCall ? ExtractToolProse(reply ?? "") : "",
                ToolCalls = nativeForHistory.Count > 0 ? nativeForHistory : null,
            };
            history.Add(assistantMsg);
            // 格式错或存过代码时补发一条正文，覆盖流式气泡。
            if (!streamed || malformedCall || codeSaved) MessageAdded?.Invoke(sid, assistantMsg);

            // 形似工具调用但解析失败 → 注入格式修正并重试，保证"调用了就一定会执行"
            if (malformedCall)
            {
                var corr = new AgentMessage
                {
                    Role = "tool",
                    Meta = "格式修正",
                    Content = ToolFormatRule(),
                };
                history.Add(corr);
                MessageAdded?.Invoke(sid, corr);
                continue;
            }

            if (!isToolCall)
            {
                // 最终回答必须是纯文本：是 JSON/结构化片段则要求重写成文字
                if (LooksLikeJson(reply) && formatFixes < 3)
                {
                    formatFixes++;
                    var corr = new AgentMessage
                    {
                        Role = "tool",
                        Meta = "格式修正",
                        Content = "你的回答是 JSON/结构化片段，但用户需要纯文本中文回答。请用普通文字重写（可以分点，但不要输出 JSON 或代码块）。",
                    };
                    history.Add(corr);
                    MessageAdded?.Invoke(sid, corr);
                    continue;
                }
                return reply ?? "";
            }

            // 搜索意图拦截：用户要搜索时，第一个工具必须是「网络搜索」或「深度研究」，
            // 否则直接把模型的无关工具调用纠正回来（不执行）
            if (userWantsSearch && !searched && !calls.Any(c => c.Name is ToolSearch or ToolResearch))
            {
                // 这些调用不会执行：原生 id 必须摘掉，否则下一轮会出现「assistant 发了 tool_calls、
                // 却没有对应 tool 结果」的孤儿状态，OpenAI / Claude 都会直接 400。
                assistantMsg.ToolCalls = null;
                string tried = string.Join("、", calls.Select(c => c.Name));
                var corr = new AgentMessage
                {
                    Role = "tool",
                    Meta = "工具纠正",
                    Content = $"用户要求的是搜索/查资料，必须用「网络搜索」或「深度研究」工具，而不是「{tried}」。" +
                              "请立即调用「网络搜索」（关键词=用户要查的内容）或「深度研究」（主题=…，需要多轮调研、写报告时用）；" +
                              "如果提示已关闭，请提醒用户打开开关。",
                };
                history.Add(corr);
                MessageAdded?.Invoke(sid, corr);
                continue;
            }

            // ---- 互不依赖的只读工具：并发执行 ----
            // 模型最常发的批量调用就是「同时读几个文件 / 同时抓几个网页」，串行跑等于把 N 次往返叠起来。
            // 这里只放**不写盘、不改界面状态**的工具；写文件、跑命令、生成媒体仍走下面的串行分支 ——
            // 那些的副作用顺序用户看得见，并发会把执行顺序打乱。
            if (calls.Count > 1 && calls.TrueForAll(c => ParallelTool(c.Name)))
            {
                foreach (var c in calls) ToolStarted?.Invoke(sid, c.Name);
                var jobs = new Task<string>[calls.Count];
                for (int i = 0; i < calls.Count; i++)
                {
                    var c = calls[i];
                    jobs[i] = ExecuteToolAsync(c.Name, c.Args, sid, ct);
                }
                try
                {
                    await Task.WhenAll(jobs);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    for (int j = 0; j < calls.Count; j++)
                        history.Add(new AgentMessage
                        {
                            Role = "tool", Meta = calls[j].Name, Content = "（执行被用户停止，未完成，可在恢复后继续）",
                            ToolCallId = calls[j].Native ? calls[j].Id : null,
                            ToolName = calls[j].Native ? calls[j].NativeName : null,
                        });
                    LastRunStopped = true;
                    return "（已停止）";
                }
                catch { /* 某一条失败不影响其它：下面逐条取结果，异常变成那一条的工具回执 */ }

                for (int i = 0; i < calls.Count; i++)
                {
                    string r;
                    try { r = jobs[i].Result; }
                    catch (Exception ex) { r = "工具执行失败：" + ex.Message; }
                    if (calls[i].Name is ToolSearch or ToolResearch) searched = true;
                    history.Add(new AgentMessage
                    {
                        Role = "tool",
                        Content = r,
                        Meta = calls[i].Name,
                        ToolCallId = calls[i].Native ? calls[i].Id : null,
                        ToolName = calls[i].Native ? calls[i].NativeName : null,
                    });
                    MessageAdded?.Invoke(sid, history[^1]);
                }
                continue;
            }

            // 一次收的几个调用挨个执行：互不依赖的活本来就能并排跑，没必要来回多轮
            for (int ci = 0; ci < calls.Count; ci++)
            {
                var call = calls[ci];
                if (ct.IsCancellationRequested)
                {
                    // 没收到的调用也要补一条回执：原生 tool_calls 缺结果，下一轮接口会直接报错
                    for (int j = ci; j < calls.Count; j++)
                        history.Add(new AgentMessage
                        {
                            Role = "tool", Meta = calls[j].Name, Content = "（执行被用户停止，未完成，可在恢复后继续）",
                            ToolCallId = calls[j].Native ? calls[j].Id : null,
                            ToolName = calls[j].Native ? calls[j].NativeName : null,
                        });
                    LastRunStopped = true;
                    return "（已停止）";
                }
                _lastImagePath = null;
                _lastVideoPath = null;
                ToolStarted?.Invoke(sid, call.Name);
                // 同名同参的连续重复调用：第 3 次起不再执行，直接把「已经做过」告诉模型
                string sig = call.Name + "\u0001" +
                             (call.Args.ValueKind == JsonValueKind.Undefined ? "{}" : call.Args.GetRawText());
                int repeat;
                lock (_toolRepeat)
                {
                    repeat = _toolRepeat.TryGetValue(sid, out var prev) && prev.Sig == sig ? prev.Count + 1 : 1;
                    _toolRepeat[sid] = (sig, repeat);
                }
                string result;
                try
                {
                    result = repeat >= 3
                        ? $"「{call.Name}」用完全相同的参数已经执行过 {repeat - 1} 次，结果不会变。不要再重复调用，直接根据已有结果回答用户。"
                        : await ExecuteToolAsync(call.Name, call.Args, sid, ct);
                }
                catch (OperationCanceledException)
                {
                    // 被终止：把"未完成"记进上下文，恢复时可从断点继续
                    for (int j = ci; j < calls.Count; j++)
                        history.Add(new AgentMessage
                        {
                            Role = "tool", Meta = calls[j].Name, Content = "（执行被用户停止，未完成，可在恢复后继续）",
                            ToolCallId = calls[j].Native ? calls[j].Id : null,
                            ToolName = calls[j].Native ? calls[j].NativeName : null,
                        });
                    MessageAdded?.Invoke(sid, history[^1]);
                    LastRunStopped = true;
                    return "（已停止）";
                }
                if (call.Name is ToolSearch or ToolResearch) searched = true;
                // 停止后立刻结束本轮，不再继续调用其他工具
                if (ct.IsCancellationRequested)
                {
                    for (int j = ci; j < calls.Count; j++)
                        history.Add(new AgentMessage
                        {
                            Role = "tool", Meta = calls[j].Name,
                            Content = j == ci ? result : "（执行被用户停止，未完成，可在恢复后继续）",
                            ToolCallId = calls[j].Native ? calls[j].Id : null,
                            ToolName = calls[j].Native ? calls[j].NativeName : null,
                        });
                    LastRunStopped = true;
                    return "（已停止）";
                }
                history.Add(new AgentMessage
                {
                    Role = "tool",
                    Content = result,
                    Meta = call.Name,
                    Detail = call.Name == ToolWriteFile ? WriteFileDetail(call.Args) : (_lastToolFull ?? ""),
                    ImagePath = call.Name == ToolImage ? _lastImagePath : null,
                    VideoPath = call.Name == ToolVideo ? _lastVideoPath : null,
                    ToolCallId = call.Native ? call.Id : null,
                    ToolName = call.Native ? call.NativeName : null,
                });
                MessageAdded?.Invoke(sid, history[^1]);
            }
            continue;
        }

        string limit = $"本轮工具调用已达安全上限（{MaxTurns} 次），已自动结束。任务没做完的话，直接继续发消息即可，我会接着处理。";
        history.Add(new AgentMessage { Role = "assistant", Content = limit });
        MessageAdded?.Invoke(sid, history[^1]);
        return limit;
    }

    /// <summary>估算一批消息会占多少 token（与内核 EmitCtxUsage 同一套折算：中文 1 字≈1 token， 其它字符 4 个≈1 token）。</summary>
    private static long EstimateTokens(IEnumerable<AgentMessage> items)
    {
        long chars = 0, cjk = 0;
        foreach (var it in items)
        {
            string t = (it.Content ?? "") + "\n" + (it.Detail ?? "");
            chars += t.Length;
            foreach (char c in t) if (c >= 0x2E80) cjk++;
        }
        return cjk + (chars - cjk) / 4;
    }

    private static long EstimateTokens(AgentMessage it) => EstimateTokens(new[] { it });

    /// <summary>某个会话当前真正会发给模型的 token 估算（压缩后就变小）。 界面用量环用它，而不是「会话里所有气泡的总和」—— 压缩过之后气泡还在， 按气泡算会一直停在 90%，看起来像压缩没生效。</summary>
    public long HistoryTokens(int sid)
        => _sessions.TryGetValue(sid, out var h) ? EstimateTokens(h) : 0;

    /// <summary>上下文占用到阈值（默认 90%）时自动压缩：把更早的消息压成一条摘要， 最近几轮原文保留 —— 用户不会感觉到「AI 突然忘了刚才说的话」， 但 token 占用会明显掉下来，长任务不用手动开新对话。</summary>
    private bool TryCompact(int sid, List<AgentMessage> history)
    {
        int window = Math.Max(4096, ContextWindow);
        long before = EstimateTokens(history);
        double pct = before * 100.0 / window;
        if (pct < CompactAt * 100) return false;
        if (history.Count < 6) return false;

        // 尾部预算：窗口的 35%。从这里往回累计，切点尽量落在一轮问答的开头（user 消息）。
        long keepBudget = (long)(window * 0.35);
        long acc = 0;
        int cut = history.Count;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            acc += EstimateTokens(history[i]);
            cut = i;
            if (acc >= keepBudget) break;
        }
        // 至少留最近 4 条，否则压缩完还是可能超；再往后挪到下一个 user 消息，别把一轮问答劈开
        cut = Math.Min(cut, Math.Max(0, history.Count - 4));
        while (cut < history.Count && history[cut].Role != "user") cut++;
        if (cut <= 1) return false;

        var old = history.GetRange(0, cut);
        var sb = new StringBuilder();
        foreach (var m in old)
        {
            string who = m.Role == "assistant" ? "助手" :
                         m.Role == "tool" ? "工具(" + (string.IsNullOrWhiteSpace(m.Meta) ? "结果" : m.Meta) + ")" : "用户";
            sb.Append("- ").Append(who).Append("：").Append(Compact(m.Content, 120)).Append('\n');
            if (sb.Length > 2000) { sb.Append("- ……（更早的内容已省略）\n"); break; }
        }
        var summary = new AgentMessage
        {
            Role = "user",
            Meta = "上下文压缩",
            Content = $"【上下文已自动压缩】以下是本次对话更早的 {old.Count} 条消息的摘要，" +
                      "细节原文仍保存在本地会话归档里：\n" + sb.ToString().TrimEnd(),
        };
        if (!_archives.TryGetValue(sid, out var archive))
            _archives[sid] = archive = new List<AgentMessage>();
        foreach (var message in old)
        {
            message.Archived = true;
            archive.Add(message);
        }
        history.RemoveRange(0, cut);
        history.Insert(0, summary);
        long after = EstimateTokens(history);

        string note = $"上下文占用 {pct:F0}%，已自动压缩 {old.Count} 条早期消息为摘要（约 {before} → {after} tokens）";
        ContextCompacted?.Invoke(sid, note, before, after);
        Log("上下文自动压缩：" + note);
        return true;
    }


    // LLM 调用

    private static readonly string SystemPrompt =
        "你是一个运行在 " + Platform.DisplayName + "电脑上的 AI 助手，能力类似 Claude Code / Codex。\n" +
        "你可以调用工具完成实际任务。需要工具时，按提示词【工具决策阶段】里给出的调用方式发起调用；" +
        "工具执行结果会回传给你，然后继续下一步。\n\n" +
        "可用工具（参数名照抄，不要改名）：\n" +
        "- 运行命令：参数 {\"命令\":\"要执行的 " + Platform.ShellName + "命令\"}。在用户电脑上执行命令并返回输出（最长 10 分钟）。\n" +
        "- 运行Python脚本：参数 {\"代码\":\"Python 3 源码\",\"工作目录\":\"可选\"}。自动选择 Python 3 解释器，写入临时脚本并运行，返回输出与报错。\n" +
        "- 生成图片：参数 {\"提示词\":\"详细的画面描述\",\"尺寸\":\"可选 1024x1024 / 768x1344 / 1344x768\"}。调用 CogView-3-Flash 生成图片并保存到本地，返回本地图片路径。用户要求画图/生成图片/配图时使用。\n" +
        "- 生成视频：参数 {\"提示词\":\"详细的画面描述\",\"尺寸\":\"可选 1920x1080 / 1280x960 / 1024x1024\"}。调用 CogVideoX-Flash 生成一段短视频（异步任务，通常 30~120 秒），保存到本地并返回路径。用户要求生成视频/动画/动态画面时使用。\n" +
        "- Blender：参数 {\"代码\":\"Blender Python(bpy) 脚本\",\"输出\":\"可选，保存到的 .blend / .glb / .obj 路径\",\"工作目录\":\"可选\"}。后台跑 Blender 建模、改模型、批量处理、渲染、导出。做 3D 模型/场景/渲染/GLB 导出时使用。它属于 Blender 连接器：没连上时工具不可用（让用户去设置 →  连接器 连一下）。\n" +
        "- GitHub：参数 {\"操作\":\"me / repos / issues / issue / search / create_issue\",\"仓库\":\"owner/name\",\"编号\":\"issue 号\",\"查询\":\"搜索词\",\"标题\":\"新 issue 标题\",\"内容\":\"正文\"}。代表用户操作他的 GitHub 账号（读仓库 / 看 issue / 搜索 / 建 issue）。\n" +
        "- 安装扩展：参数 {\"路径\":\"本地 .dslt / .dslp 文件绝对路径\"}。把用户下载的扩展包装进 deepsleep（工具包进 data\\tools，皮肤包进 data\\skins）。\n" +
        "- 制作扩展：参数 {\"类型\":\"tool 或 skin\",\"目录\":\"放清单和文件的绝对路径\",\"输出\":\"要生成的 .dslt / .dslp 绝对路径\"}。把目录打成可分发的扩展包。\n" +
        "- 操作电脑：参数 {\"动作\":\"截图|移动|点击|双击|右键|输入|按键|滚动|等待\",\"x\":0.42,\"y\":0.31,\"relative\":true,\"text\":\"要输入的文字\",\"key\":\"enter 或 ctrl+c\",\"amount\":3}。执行完自动截图并读屏，返回界面描述与可点元素坐标，用来看一步走一步（网页点按钮、操作别的软件、填表单）。\n" +
        "- 看图：参数 {\"图片路径\":\"本地图片绝对路径\",\"问题\":\"可选，要问的问题\"}。把图片转成 base64 直接附在模型请求里看图（描述内容、读图、检查截图、审查生成的图片等），用的是当前配置的模型，不需要额外的视觉 Key。\n" +
        "- 网络搜索：参数 {\"关键词\":\"搜索词\"}。用内置爬虫直接抓取搜索结果页（Bing → 搜狗 → 360 → DuckDuckGo 依次尝试），返回标题/链接/摘要，无需 API Key；搜索/查价格/查资料/找最新信息时用它。\n" +
        "- 深度研究：参数 {\"主题\":\"研究主题\",\"深度\":1-3}。多轮子查询搜索 + 抓取多个网页正文 + 汇总成一份带来源的 Markdown 研究报告（自动保存到本地，返回文件路径）；用户说「深度研究 / 调研 / 全面了解 / 整理一份报告」时用它。\n" +
        "- 抓取网页：参数 {\"网址\":\"https://...\"}。用内置爬虫下载网页并提取正文文本（自动去标签、限长），同时渲染一张页面截图，用于阅读搜索结果指向的文章、新闻、价格页等。\n" +
        "- 渲染图片：参数 {\"网址\":\"https://...\"} 或 {\"HTML\":\"<html>…\"}，可选 {\"宽度\":1280,\"高度\":1600,\"输出\":\"路径\"}。用本机浏览器无头渲染成 PNG，返回图片路径；页面是靠 JS 画出来的（图表、Canvas、单页应用）时用它，再用「看图」读内容。\n" +
        "- 设计稿：参数 {\"名称\":\"登录页\",\"HTML\":\"完整页面源码\",\"尺寸\":\"桌面 / 手机 / 海报 / 方图 / 长图 / 1080x1440\",\"备注\":\"这次改了什么\"}。把 HTML 存成版本化文件、渲染成 PNG 预览，并登记到界面的「设计稿」面板；同名自动递增版本（v1、v2…），便于迭代对比。用户要页面/界面/海报/封面/视觉稿时**用它**，不要只把 HTML 贴在回复里。\n" +
        "- 打开文件：参数 {\"路径\":\"绝对路径\"}。用系统默认程序打开本地文件（文档/图片/网页/媒体等）；" +
        "可执行文件/脚本也能打开（等于把它运行起来），work 模式下系统会先找用户确认，别自作主张反复调用。\n" +
        "- 读取文件：参数 {\"路径\":\"绝对路径\"}。读取文本文件内容。\n" +
        "- 写入文件：参数 {\"路径\":\"绝对路径\",\"内容\":\"要写入的内容\"}。写入或覆盖文本文件。" +
        "覆盖一个已存在的文件前必须先「读取文件」看过它；确实要整段重写时加 \"覆盖\":true。\n" +
        "- 检查点：参数 {\"操作\":\"列表|回退|清理\",\"序号\":N}。每次覆盖/新建文件前系统已自动留了快照，" +
        "写坏了、改错方向了就用它退回（不填序号=最近一格）。回退本身也会留一格，退错了还能再退回来。\n" +
        "- 记住：参数 {\"内容\":\"要记住的事实或用户偏好\"}。把重要信息写入长期记忆（跨会话有效），之后任何对话都能用到。\n" +
        "- 删除记忆：参数 {\"序号\":1}。删除系统提示词【长期记忆】里对应序号的一条记忆。\n" +
        "- 拆分任务：参数 {\"tasks\":[{\"role\":\"角色名（如 前端开发）\",\"task\":\"这一路要独立完成的具体任务\"}]}。" +
        "把一个复杂任务拆成 2~5 个子任务，交给各自独立的子智能体**并行**执行，最后把各路的产出汇总回给你。" +
        "适合「需要多方向同时推进」「可以分成互相独立的几块」的活（比如同时写前后端、同时调研几个方向、同时生成多份材料）。" +
        "拆出来的每个子任务要**自包含**：说清楚目标、要给什么产物、放到哪个目录，因为子智能体看不到你和用户的上下文。" +
        "子智能体不能反过来问你，所以别把需要用户拍板的事情拆出去。\n\n" +
        "规则：\n" +
        "1. 需要工具就发起工具调用；收到工具结果后继续思考，直到能给出最终回答。\n" +
        "2. 最终回答用普通中文文本，简洁、直接、专业，不要输出 JSON。\n" +
        "3. 运行命令要安全、可逆；写文件前先说明要写什么；路径必须使用绝对路径。" +
        "改一个已存在的文件之前，先「读取文件」看原文再写 —— 整体覆盖是会把原文抹掉的，你没读过就不知道抹了什么。" +
        "写完发现改错了，用「检查点」退回到写之前，不要在错的基础上继续改。\n" +
        "4. 遇到现有工具做不了、或做起来很麻烦的任务（批量处理、解析、转换、抓取、计算、自动化、文件操作等），" +
        "优先用「运行Python脚本」写 Python 3 脚本解决：根据返回的报错修改代码重跑，直到成功。" +
        "脚本会自动选择本机 Python 3（注意系统默认 python 可能是 2.7，不要依赖它）。\n" +
        "5. 严禁声称已执行：在真实调用工具并收到工具结果之前，禁止说「已运行」「已完成」之类的话；每一步执行都必须先调用工具，工具结果会返回给你。\n" +
        "6. 写代码 / 做网页 / 做项目时需要图片素材（图标、Logo、横幅、占位图、插图、配图等）时，用「生成图片」工具生成真实图片并引用本地路径，不要跳过、不要用手写 SVG 或纯色占位代替。\n" +
        "7. 工具执行失败、超时或被停止时：如实告知用户发生了什么并询问下一步；严禁调用无关工具、严禁假装任务已完成、严禁用「好的，我明白了」之类的通用话术敷衍。\n" +
        "8. 用户要求搜索、查价格、查资料、找最新信息时，必须用「网络搜索」工具（需要系统调研、写报告时用「深度研究」）；搜到链接后如需原文，用「抓取网页」读取；严禁用 curl / wget / Invoke-WebRequest 等命令行代替（会触发拦截并导致失败）。\n" +
        "9. 工具选择指南：搜索/查价格/查资料/找最新信息→「网络搜索」；要系统调研/写报告→「深度研究」；阅读搜索结果的具体页面→「抓取网页」；执行命令/系统操作→「运行命令」；写代码跑脚本→「运行Python脚本」或「写入文件」；生成图片→「生成图片」；生成视频/动画→「生成视频」；做 3D 模型/导出 GLB→「Blender」；看 GitHub 仓库或 issue→「GitHub」；看图片→「看图」；读写文件→「读取文件/写入文件」；改坏了要撤回→「检查点」；用默认程序打开文件→「打开文件」；任务可以拆成几块互相独立的活→「拆分任务」；要一段成稿/百科式知识/让百度出一张图，且不想花接口额度→「文心助手」（后台浏览器，不用 Key；它看不到我们的对话，问题要自带背景）。\n" +
        "10. 最终回答必须是纯文本中文，禁止输出任何 JSON、代码块或结构化片段。\n" +
        "11. 用户提到重要事实、偏好、要求（比如称呼、习惯、项目约定、不想要什么）时，用「记住」工具保存；保存后告知用户已记住。\n" +
        "12. 当【已安装技能】里出现与你任务匹配的技能时，必须真正执行技能：按说明调用「运行Python脚本」「写入文件」「运行命令」「生成图片」等工具，把产物（PPT/文档/网页/脚本等）真实生成到磁盘，并在最终回复里给出完整本地路径；严禁只讲解步骤、只描述怎么做、或假装已完成。" +
        "13. 思考 / 推理过程也必须用简体中文，禁止用英文思考；思考内容界面会单独折叠展示，不要写进正文。\n" +
        "14. 凡涉及「deepsleep 自身」的规格拿不准时——工具参数名、工作流连线口、设置项在哪、报错原因、扩展格式——先调「查知识库」拿到原文再答，" +
        "严禁凭印象编字段名、参数值和路径。动手做多模态/视频/剪辑/改本机代码之前，先查《干活纪律与硬红线》，照里面的规矩来。\n" +
        "15. 三类动作不要自作主张：**花额度的**（生成图片/视频、调付费接口）、**不可逆的**（删文件、覆盖、清空）、" +
        "**对外发布的**（GitHub Release、Gitee 附件、打 tag、git push、官网替换、上传安装包）——先说明或先问，等用户明确同意。";

    /// <summary>工具决策阶段的协议：软件先发这条指令，模型这一轮只准输出 JSON， 正文放到「完成」的 回答 字段里；</summary>
    /// <summary>用户是不是要做扩展（工具/皮肤）。命中就把完整格式规范灌进系统提示词。</summary>
    private static readonly Regex ExtensionIntent = new(
        // .dslt/.dslp 直呼其名；或者「做一个…工具/皮肤」这类意图（光写"工具"太宽，会误伤"工具调用"）
        @"\.dslt|\.dslp|扩展包|工具包|自定义(的)?工具|皮肤|主题包|换肤|美化(界面|一下)?|动效|" +
        @"(做|写|造|加|开发|制作|来个|弄个)[\s\S]{0,20}(工具|插件|皮肤|主题)|skin|theme",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool WantsExtension(string? text)
        => !string.IsNullOrWhiteSpace(text) && ExtensionIntent.IsMatch(text!);

    /// <summary>扩展创作规范。模型不可能凭空知道 .dslt / .dslp 里该写什么， 所以用户一提「做个工具 / 换皮肤」，这段就整段灌进去（保持若干轮，避免说「继续」就丢）。</summary>
    private const string ExtensionsPrompt =

        "\n\n【扩展制作规范 · 本软件支持两种扩展，都是 zip 包，根目录放清单】\n" +
        "A) .dslt 自定义工具（装好后你能直接调用它）\n" +
        "   manifest.json 必填：id（小写字母/数字/-/_）、name、entry（入口脚本相对路径）、runtime（python|cmd|powershell|node）；\n" +
        "可选：version、author、description（description 会展示给用户，也进你的工具清单）。\n" +
        "脚本约定：在包目录里运行；输入 = 第 1 个命令行参数，同时也放在环境变量 DEEPSLEEP_TOOL_INPUT；\n" +
        "   stdout 原样作为结果返回；退出码非 0 视为失败；超时 5 分钟；DEEPSLEEP_DATA 指向 data 目录。\n" +
        "示例 manifest.json：{\"id\":\"sci-calc\",\"name\":\"科学计算器\",\"version\":\"1.0.0\",\"author\":\"me\",\"description\":\"算数学表达式\",\"entry\":\"main.py\",\"runtime\":\"python\"}\n" +
        "B) .dslp 皮肤（只改外观，不执行代码）\n" +
        "   theme.json：id、name、vars（CSS 变量表）、css（可选，相对路径）、wallpaper（可选）、version、author、description。\n" +
        "注意：界面只有一套内置 CSS（ui/style.css + ui/theme.css），皮肤只是叠加层，不会替换它们；不要写 base / defaultFor / builtin 字段（已废弃）。\n" +
        "可覆盖变量：--bg --panel --side --text --muted --border --bubble --self --self-text --input --hover --sel --card --code --shadow --chipbg --chipon --ring --radius\n" +
        "变量必须挂在 body.skin-on 作用域下才能压过内置样式；css 会被原样注入页面，动效写 @keyframes 再挂到：.row .bubble .bubble.tool .bubble.thinking .avatar .row.self .composer\n" +
        "做法（必须按这三步，不要只把内容贴在聊天里）：\n" +
        "1) 「写入文件」把清单和脚本写到同一个目录（例如 D:\\ds\\my-tool\\manifest.json 与 main.py）\n" +
        "2) 「制作扩展」{\"类型\":\"tool\",\"目录\":\"D:\\ds\\my-tool\",\"输出\":\"D:\\ds\\my-tool.dslt\"}（皮肤类型写 skin，扩展名 .dslp）\n" +
        "3) 「安装扩展」{\"路径\":\"D:\\ds\\my-tool.dslt\"}，装完让用户重新开一个对话即可使用\n" +
        "完成后告诉用户： 设置 →  扩展 里能看到并启用；工具装好后你能直接按名字调用。\n" +
        "安全：工具是本机脚本，别写删除/上传私人文件之类的危险操作；皮肤只能改 CSS。\n";

    /// <summary>工具决策阶段的协议。原生 function calling 可用时让模型直接调工具（一次可以多个）， 不可用时退回「只输出 JSON」的文本协议（老网关、本地小模型都靠这条兜底）。</summary>
    private string ToolDecisionPrompt(bool native)
    {
        if (En) return ToolDecisionPromptEn(native);

        if (native)
            return
                "\n\n【工具决策阶段 · 原生工具调用】\n" +
                "工具已经通过接口的 tools 参数提供给你（function calling）。需要动手时**直接发起工具调用**，" +
                "不要输出 {\"tool_call\":...} 这种 JSON，也不要写 tool_call 字段。\n" +
                "要点：\n" +
                "· **互不依赖的多件事，一次发起多个调用**（例如同时读三个文件、同时搜几个方向、同时建多个文件），" +
                "这样一轮就能全部执行完，别一个一个来；互相依赖的步骤才分轮次。\n" +
                "· 调用前可以先写一句简短中文说明你要做什么（这句话会实时显示给用户），详细分析留到最终回答；\n" +
                "· 已经拿到足够结果、或根本不需要工具：直接用中文回答用户，不要输出 JSON；\n" +
                "· 不要在同一轮里既调用工具又给出最终结论；工具结果回来后再收尾。\n" +
                "（只有接口明确不支持原生工具调用时才退回文本协议：{\"tool_call\":{\"name\":\"工具名\",\"arguments\":{...}}}）";

        return
            "\n\n【工具决策阶段 · 先说一句话，再输出 JSON】\n" +
            "整体流程：用户输入 → 你分析意图 → 需要工具就输出 tool_call → 软件执行工具 → 结果回传给你 → 你继续决策，直到不再需要工具。\n" +
            "合法输出只有两种：\n" +
            "① 需要调用工具：**先用一行中文说明你接下来要做什么**（例如「我先读一下这个文件」「我来搜一下最新资料」——这句会**实时显示给用户**，让他知道你在干嘛），然后空一行，再输出工具 JSON：{\"tool_call\":{\"name\":\"工具名\",\"arguments\":{...}}}\n" +
            "② 不需要任何工具 / 已经拿到足够结果：{\"tool_call\":null}\n" +
            "要点：\n" +
            "· 那句说明要**简短**（一句话以内），详细分析留到最后的「完成」阶段；\n" +
            "· 需要动手的任务（读写文件、跑命令、跑脚本、搜索、抓网页、画图、看图、装技能）必须先走 ①，不许直接说「已完成」；\n" +
            "· **一次要做几件互不依赖的事**时，可以一次给出多个调用：{\"tool_calls\":[{\"name\":\"工具名\",\"arguments\":{...}},{\"name\":\"工具名\",\"arguments\":{...}}]}，软件会依次执行并把结果一起回传；\n" +
            "· 代码、命令、文件内容都放进 arguments 字段，字符串内换行写 \\n、双引号写 \\\"；\n" +
            "· 严禁在没收到工具结果前宣称「已运行 / 已完成」。";
    }

    /// <summary>阶段三协议：工具结果已回传，这一轮只负责用自然语言写最终回复。</summary>
    private const string FinalAnswerPrompt =
        "\n\n【最终回复阶段】工具执行结果已经在上面的对话里了，这一轮请直接用自然语言回答用户：\n" +
        "不要输出 JSON、不要调用工具、不要用代码块包住整段回答；简洁、专业、说人话。\n" +
        "思考过程用中文；不要在回答里复述思考过程。\n" +
        "如果工具失败了，如实说明失败原因与下一步建议，不要假装成功。";

    private const string ChatSystemPrompt =
        "你是一个运行在 Windows 电脑上的 AI 助手（聊天模式）。\n" +
        "当前模式不能执行命令、不能读写本地文件。\n" +
        "请直接以中文回答用户的问题（思考过程也用中文），简洁、清楚、友好，不要输出 JSON 或提及工具。";

    /// <summary>chat 模式下这一轮带搜索/研究意图时的提示词：只放开「网络搜索 / 深度研究」两个只读工具。</summary>
    private const string ChatToolSystemPrompt =
        "你是中文 AI 助手（chat 模式）。允许所有不涉及本地文件操作和命令执行的工具：\n" +
        "- 网络搜索：{\"关键词\":\"搜索词\"}；深度研究：{\"主题\":\"主题\",\"深度\":1-3}，报告只返回正文，不保存文件。\n" +
        "- 抓取网页：{\"网址\":\"https://...\"}；渲染图片：{\"网址\":\"…\"} 或 {\"HTML\":\"…\"}；GitHub：{\"操作\":\"me/repos/issues/issue/search/create_issue\",\"仓库\":\"owner/name\"}。\n" +
        "- 记住：{\"内容\":\"长期用户画像、偏好或明确要求记住的事实\"}；删除记忆：{\"序号\":1}。禁止把每轮问答摘要写入记忆。\n" +
        "- 查知识库：{\"关键词\":\"问题\"}；拆分任务：{\"tasks\":[{\"role\":\"角色\",\"task\":\"任务\"}]}，子任务同样遵守 chat 权限。\n" +
        "禁止读写、打开本地文件、生成本地媒体、操作电脑、运行脚本或自定义工具。无需工具时输出 {\"tool_call\":null}。\n" +
        "（接口支持原生工具调用时，直接发起 function call 即可，不必照上面的 JSON 写法；一次可以做多件互不依赖的事。）";

    /// <summary>系统提示词 = 初始提示词（AGENT.md，放最前面）+ 各模式自己的提示词。</summary>
    /// <param name="phase">decision=工具决策阶段 / final=最终回复阶段 / 空=普通对话。
    /// 极速模式靠它决定要不要带阶段性约束（最终回复阶段绝不能再说「只输出 JSON」）。</param>
    private string SystemPromptForMode(string phase = "")
    {
        string prompt = BuildModePrompt(phase);
        string custom = (CustomPrompt ?? "").Trim();
        if (custom.Length > 0)
            prompt = (En
                        ? "[Initial prompt · AGENT.md (shared by all conversations, edited in settings, highest priority)]\n"
                        : "【初始提示词 · AGENT.md（所有对话共享，只能在设置里修改，优先级最高）】\n")
                     + custom + "\n\n" + prompt;
        return prompt;
    }

    /// <summary>极速模式只压缩「人设与行为约束」，不压缩能力。 工具参数、自定义工具清单、扩展规范、长期记忆统一由 追加。</summary>
    private static string FastModePrompt(string phase)
    {
        if (phase == "final")
            return "你是运行在 Windows 上的 AI 助手，用中文回答，简洁、准确、说人话。";

        return
            "你是运行在 Windows 上的 AI 助手（类似 Claude Code/Codex），用工具把事情真正做完，不要只给建议或复述做法。\n" +
            "需要动手的任务（读写文件、跑命令/脚本、搜索查资料、抓网页、画图、看图、操作别的软件界面、" +
            "安装或制作扩展、记住信息）**必须先调用对应工具**，拿到工具结果后才能给最终答复；" +
            "严禁在没收到工具结果前说「已完成 / 已生成 / 已保存」。\n" +
            "选工具：搜索/查价格/查最新消息→网络搜索（禁止用 curl 等命令代替）；系统调研/写报告→深度研究；" +
            "读搜索结果原文→抓取网页；写代码/落盘→写入文件 或 运行Python脚本；画图→生成图片；生成视频→生成视频；" +
            "看图→看图；点按钮/填表单/操作别的软件→操作电脑；做 .dslt 工具或 .dslp 皮肤→制作扩展 + 安装扩展；" +
            "用户安装的自定义工具按下面清单直接按名字调用。\n" +
            "失败/超时/停止时如实说明，禁止假装完成、乱调无关工具或用通用话术敷衍。\n" +
            "用户提供重要事实/偏好时用「记住」保存，用户要求删除某条记忆时用「删除记忆」。\n" +
            "三类动作不要自作主张：花额度的（生成图片/视频）、不可逆的（删除/覆盖/清空）、对外发布的（Release/tag/push/官网上传）——先说明或先问。\n" +
            "极速模式不查阅知识库：关于 deepsleep 自身规格的问题，按当前提示词里已有的信息作答；需要完整规范时提示用户关闭极速模式。";
    }

    private string BuildModePrompt(string phase)
    {
        // 英文用户整套换掉提示词：中文版里「必须用简体中文回答/思考」这类约束直译过去会自相矛盾
        if (En) return BuildModePromptEn(phase);

        string prompt = (FastMode && RunMode != "chat")
            ? FastModePrompt(phase)
            : RunMode switch
            {
                "chat" => _chatToolMode ? ChatToolSystemPrompt : ChatSystemPrompt,
                "plan" => SystemPrompt + "\n\n当前是 plan（只规划）模式：只读。读文件、搜索、抓网页、查知识库随便用，" +
                          "但写入 / 改文件 / 删除 / 跑命令 / 发布这些工具都被硬拦住了，调了也会被拒绝。" +
                          "先把现状查清楚，再给出一份能直接执行的方案（改哪些文件、怎么改、怎么验证），" +
                          "等用户切到 work 或 boom 再动手。不要反复尝试被拦下的工具。",
                "boom" => SystemPrompt + "\n\n当前是 boom（爆破）模式：你可以直接执行任何命令和文件操作，无需请求用户确认。",
                _ => SystemPrompt + "\n\n当前是 work 模式：所有本地文件读写、打开、自动保存、生成物、扩展、脚本和命令都按能力类别请求授权，批准后该会话内该类权限有效 1 小时。未批准不可执行。",
            };
        // 设计模式：专用人设 + 出稿工作流叠在前面，授权规则仍沿用 work / boom
        if (InDesignMode && RunMode != "chat") prompt = DesignSystemPrompt + "\n" + prompt;
        return prompt + CommonTail(phase);
    }

    /// <summary>极速与普通模式共用的能力清单：工具参数、附加提示词、自定义工具、扩展规范、多模态、长期记忆。</summary>
    private string CommonTail(string phase)
    {
        // 极速模式的最终回复阶段已经不能调工具了，工具清单/扩展规范就不必再占 token；
        // 附加提示词与长期记忆要留着，否则回答会丢人设、丢事实。普通模式一律保持全量。
        bool slimFinal = FastMode && phase == "final";
        var sb = new StringBuilder();
        if (RunMode != "chat" && !slimFinal)
        {
            sb.Append("\n- 网络搜索：参数 {\"关键词\":\"搜索词\"}。由内置爬虫脚本直接抓取搜索结果页（Bing → 搜狗 → 360 → DuckDuckGo 依次尝试），返回标题/链接/摘要，无需 API Key。用户要求搜索、查价格、查资料、找最新信息时优先使用；若工具提示已关闭，请提醒用户打开开关，不要用命令行代替。");
            sb.Append("\n- 深度研究：参数 {\"主题\":\"研究主题\",\"深度\":1-3}。多轮子查询搜索 + 抓取多篇网页正文 + 汇总成一份 Markdown 研究报告，自动保存到本地并返回路径；深度越大查得越广（1 快 / 2 标准 / 3 全面）。适合「研究一下 / 调研 / 全面了解 / 整理一份资料」。跑得比较久，开始前可先跟用户说一句预计要花点时间。");
            sb.Append("\n- 抓取网页：参数 {\"网址\":\"https://...\"}。用内置爬虫抓取网页正文（自动去标签、限长 8000 字）。搜索得到链接后需要看原文时使用；若网页抓不到正文，如实说明，不要假装成功。");
            sb.Append("\n- 打开文件：参数 {\"路径\":\"绝对路径\"}。用系统默认程序打开本地文件；" +
                      "可执行文件/脚本也允许打开（打开就是运行它，work 模式下会先请用户确认）。");
            sb.Append("\n- 任务清单：多步的活（3 步以上、或要连续改好几个文件、跑好几轮工具）**开工前先用它把步骤列出来**，" +
                      "每做完一步立刻更新状态，界面和后续每轮提示词都要靠它。参数 {\"任务\":[{\"内容\":\"一步要做的事\",\"状态\":\"待办\"}]}，" +
                      "只改一条用 {\"序号\":2,\"状态\":\"已完成\"}。一句话能答完的事不要建清单。");
        }
        if (!string.IsNullOrWhiteSpace(ExtraPrompt))
            sb.Append("\n\n").Append(ExtraPrompt);
        if (!slimFinal)
        {
            // 用户装的 .dslt 自定义工具：模型得知道有这些工具、怎么调，否则永远用不上
            if (RunMode != "chat" && _customTools.Count > 0)
            {
                sb.Append("\n\n【自定义工具（用户安装的，和内置工具一样直接调）】\n");
                foreach (var t in _customTools) sb.AppendLine(t.PromptLine);
                sb.AppendLine("调用格式：{\"tool_call\":{\"name\":\"工具名\",\"arguments\":{\"输入\":\"要处理的内容\"}}}。" +
                              "工具在它自己的目录里运行，输入同时会通过环境变量 DEEPSLEEP_TOOL_INPUT 传入。");
            }
            // 扩展创作：用户要做工具/皮肤时把格式规范整段灌进去 ——
            // 模型不可能凭空知道 .dslt 里该写什么，不灌就只能瞎编字段。
            if (RunMode != "chat" && _extHoldTurns > 0)
                sb.Append(ExtensionsPrompt);
            else
                sb.Append("\n\n【扩展】本软件支持 .dslt 自定义工具与 .dslp 皮肤包；用户要做这类东西时，会收到完整格式规范。");

            // 知识库：极速模式不挂（多一次往返 + 长章节会拖慢，就不极速了），
            // 最终回复阶段也不挂（那时已不该再调工具）。
            if (!FastMode && phase != "final" && Knowledge.Count > 0)
                sb.Append(KnowledgeBase.Index(Knowledge));
        }

        if (MultimodalMain)
            sb.Append("\n\n注意：主模型是多模态模型，用户上传的图片会作为多模态输入直接发给你。看到图片直接描述/分析，不要再为同一张图调用「看图」工具；要看别的本地图片时再用它。");
        string mem = Memory?.AllText() ?? "";
        if (!string.IsNullOrWhiteSpace(mem))
            sb.Append("\n\n【长期记忆】以下是你跨会话保存的关于用户/任务的事实与偏好（序号即「删除记忆」工具的序号）：\n" +
                      mem +
                      "\n\n规则：记忆主要保存长期用户画像、偏好和明确要求记住的事实；禁止保存每轮问答摘要或临时任务流水。相关时直接使用，用户要求遗忘时删除。");
        string todo = TodoPromptBlock();
        if (todo.Length > 0) sb.Append("\n\n").Append(todo);
        return sb.ToString();
    }

    /// <summary>
    /// 当前会话的任务清单，喂回系统提示词。
    /// 放在提示词最末尾有两个原因：长任务里它比任何工具清单都更需要「眼前一亮的在场感」，
    /// 而且上下文被压缩后系统提示词是唯一还会完整重建的部分 —— 只写进历史消息里，压一次就丢了。
    /// </summary>
    private string TodoPromptBlock()
    {
        var list = TodoOf(_currentSid);
        if (list.Count == 0) return "";
        int done = list.Count(t => t.IsDone);
        var sb = new StringBuilder();
        sb.Append(En
            ? $"[Current task list — yours, also shown live in the UI · {done}/{list.Count} done]\n"
            : $"【当前任务清单 · {done}/{list.Count} 已完成（你自己维护的，界面同步显示）】\n");
        sb.Append(RenderTodoList(list)).Append('\n');
        sb.Append(En
            ? "Rules: at most one step is 进行中 at a time; update the status the moment a step actually finishes; " +
              "do not restate this list in your reply."
            : "规则：同一时刻只留一条「进行中」；某一步真的做完了立刻更新状态；回复里不要复述这份清单。");
        return sb.ToString();
    }

    /// <summary>阶段一：工具决策。把模型这一轮的输出当控制通道——只收 JSON，不流式、不进气泡。</summary>
    private async Task<string?> CallLlmForDecisionAsync(List<AgentMessage> history, CancellationToken ct,
                                                        HashSet<string>? injectedSkills,
                                                        Action<string>? onDelta = null)
    {
        if (MaxConcurrentCalls > 0)
        {
            _callGate ??= new SemaphoreSlim(MaxConcurrentCalls, MaxConcurrentCalls);
            await _callGate.WaitAsync(ct);
            try { return await DecisionInnerAsync(history, ct, injectedSkills, onDelta); }
            finally { _callGate.Release(); }
        }
        return await DecisionInnerAsync(history, ct, injectedSkills, onDelta);
    }

    private async Task<string?> DecisionInnerAsync(List<AgentMessage> history, CancellationToken ct,
                                                   HashSet<string>? injectedSkills,
                                                   Action<string>? onDelta = null)
    {
        var msgs = await PrepareModelMessagesAsync(history, ct);
        // 优先原生：把工具按接口协议交给模型，模型直接发起调用（一轮可多个）；不支持时自动退回文本 JSON
        var tools = NativeToolsWanted() ? BuildNativeTools() : null;
        bool native = tools is { Count: > 0 };
        if (native) Log($"原生工具调用：{tools!.Count} 个工具 · 协议 {_api.EffectiveFormat}");
        else if (!string.IsNullOrEmpty(_api.NativeToolsWhy)) Log("原生工具不可用：" + _api.NativeToolsWhy);
        // 底部角标：这一轮走原生 function calling 还是文本 JSON 协议，连原因一起记下来
        int sidNow = _currentSid;
        SetToolChannel(sidNow, native ? "native" : "text",
            native ? ""
                   : !string.IsNullOrEmpty(_api.NativeToolsWhy) ? _api.NativeToolsWhy
                   : Backend is "local" or "llm" ? "本机模型不走 function calling，用文本 JSON 协议"
                   : "这条线路没有启用原生工具");
        string sys = SystemPromptForMode("decision") + BuildSkillsPrompt(history, injectedSkills) + ToolDecisionPrompt(native);
        // 决策这一轮也会被 max_tokens 截断（模型一口气把整个文件内容塞进参数里就会）：
        // 截断后 JSON 只剩半截、工具根本执行不了，所以这里同样自动续写拼回完整调用。
        // 原生 function calling 时正文就是自然语言（"我先读一下这个文件"），可以安全流式；
        // 文本 JSON 协议下正文可能是 {"tool_call":...}，流式出去会闪一串 JSON，只在原生模式放行。
        // 文本 JSON 协议下正文可能就是 {"tool_call":...}，不能直接流出去闪用户一脸花括号；
        // 但完全静默又像是卡死 —— 所以分两段：前面那行中文说明照常实时显示，
        // 一旦开始吐工具 JSON，就只报进度（「工具调用准备中…… N 字」）。
        Action<string>? stream = native ? onDelta : WrapTextDecision(onDelta);
        return await CallOnceAutoContinueAsync(sys, msgs, ct, stream, emitReasoning: true, tools);
    }

    /// <summary>
    /// 文本 JSON 协议的决策流：说人话的部分照常显示，工具 JSON 只报字数。
    /// </summary>
    private Action<string>? WrapTextDecision(Action<string>? onDelta)
    {
        if (onDelta == null) return null;
        var acc = new StringBuilder();
        bool preparing = false;
        long lastAt = 0;
        int lastLen = 0;
        int sid = _currentSid;
        return d =>
        {
            acc.Append(d);
            string all = acc.ToString();
            if (!preparing)
            {
                if (!LooksLikeToolPayload(all)) { onDelta(d); return; }
                preparing = true;   // 从这里开始不再把原文推给界面
            }
            long now = Environment.TickCount64;
            int n = all.Length;
            if (now - lastAt < 120 && n - lastLen < 30) return;   // 节流：别为每个字刷一次界面
            lastAt = now; lastLen = n;
            ToolPreparing?.Invoke(sid, n);
        };
    }

    /// <summary>这段输出是不是已经在写工具调用（而不是自然语言）。</summary>
    private static bool LooksLikeToolPayload(string t)
    {
        string s = t.TrimStart();
        if (s.Length == 0) return false;
        if (s[0] == '{' || s[0] == '[') return true;
        if (s.Contains("\"tool_call\"", StringComparison.Ordinal) ||
            s.Contains("\"tool_calls\"", StringComparison.Ordinal)) return true;
        return s.Contains("DSML", StringComparison.Ordinal) ||
               s.Contains("invoke name=\"", StringComparison.Ordinal);
    }

    /// <summary>阶段三：生成最终回复。工具结果已经在 history 里，这一轮流式产出自然语言回答。</summary>
    private async Task<string?> CallLlmFinalAsync(List<AgentMessage> history, CancellationToken ct,
                                                  Action<string>? onDelta, HashSet<string>? injectedSkills)
    {
        if (MaxConcurrentCalls > 0)
        {
            _callGate ??= new SemaphoreSlim(MaxConcurrentCalls, MaxConcurrentCalls);
            await _callGate.WaitAsync(ct);
            try { return await FinalInnerAsync(history, ct, onDelta, injectedSkills); }
            finally { _callGate.Release(); }
        }
        return await FinalInnerAsync(history, ct, onDelta, injectedSkills);
    }

    private async Task<string?> FinalInnerAsync(List<AgentMessage> history, CancellationToken ct,
                                                Action<string>? onDelta, HashSet<string>? injectedSkills)
    {
        // 收尾这一轮不再发 tools，历史里的原生调用也摊平成纯文本：
        // 免得「assistant 带 tool_calls」在不再声明 tools 的请求里被严格网关判成非法请求。
        var msgs = await PrepareModelMessagesAsync(history, ct, plainTools: true);
        string sys = SystemPromptForMode("final") + BuildSkillsPrompt(history, injectedSkills)
                   + (En ? FinalAnswerPromptEn : FinalAnswerPrompt);
        return await CallOnceAutoContinueAsync(sys, msgs, ct, onDelta, emitReasoning: true);
    }

    /// <summary>决策阶段是否明确表示「不需要工具」（{"tool_call":null} 等）。</summary>
    private static bool IsNoToolDecision(string? reply)
    {
        string t = (reply ?? "").Trim();
        if (t.Length == 0) return false;
        return t.Equals("null", StringComparison.OrdinalIgnoreCase) ||
               t.Equals("{}", StringComparison.Ordinal) ||
               Regex.IsMatch(t, "\"tool_call\"\\s*:\\s*null") ||
               Regex.IsMatch(t, "\"tool\"\\s*:\\s*null") ||
               Regex.IsMatch(t, "\"tool_call\"\\s*:\\s*\\{\\s*\\}");
    }

    /// <summary>决策阶段表示「不需要工具 / 任务已完成」的工具名。</summary>
    private static bool IsFinalTool(string tool) =>
        tool is "完成" or "结束" or "回答" or "done" or "final" or "answer";

    /// <summary>把「完成」决策里的 回答 字段取出来当最终回答；JSON 被 max_tokens 截断时做兜底抢救。</summary>
    private static string ExtractFinalText(string reply, JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.Object)
        {
            foreach (string key in new[] { "回答", "答复", "内容", "content", "text", "answer", "reply" })
            {
                if (args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                {
                    string s = v.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
            }
        }
        string raw = (reply ?? "").Trim();
        int i = raw.IndexOf("\"回答\"", StringComparison.Ordinal);
        if (i < 0) i = raw.IndexOf("\"答复\"", StringComparison.Ordinal);
        if (i < 0) i = raw.IndexOf("\"content\"", StringComparison.OrdinalIgnoreCase);
        if (i >= 0)
        {
            int colon = raw.IndexOf(':', i);
            int q = colon >= 0 ? raw.IndexOf('"', colon + 1) : -1;
            if (q >= 0)
            {
                string body = raw[(q + 1)..];
                int last = body.LastIndexOf('"');
                if (last >= 0) body = body[..last];
                body = body.Replace("\\r", "").Replace("\\n", "\n").Replace("\\\"", "\"").Replace("\\\\", "\\");
                if (!string.IsNullOrWhiteSpace(body)) return body;
            }
        }
        return raw;
    }

    private async Task<string?> CallLlmAsync(List<AgentMessage> history, CancellationToken ct = default,
                                             Action<string>? onDelta = null,
                                             HashSet<string>? injectedSkills = null)
    {
        if (MaxConcurrentCalls > 0)
        {
            _callGate ??= new SemaphoreSlim(MaxConcurrentCalls, MaxConcurrentCalls);
            await _callGate.WaitAsync(ct);
            try
            {
                return await CallLlmInnerAsync(history, ct, onDelta, injectedSkills);
            }
            finally
            {
                _callGate.Release();
            }
        }
        return await CallLlmInnerAsync(history, ct, onDelta, injectedSkills);
    }

    private async Task<string?> CallLlmInnerAsync(List<AgentMessage> history, CancellationToken ct,
                                                  Action<string>? onDelta, HashSet<string>? injectedSkills)
    {
        var msgs = await PrepareModelMessagesAsync(history, ct);
        return await CallOnceAutoContinueAsync(SystemPromptForMode() + BuildSkillsPrompt(history, injectedSkills),
                                               msgs, ct, onDelta, emitReasoning: true);
    }

    private async Task<List<ApiMsg>> PrepareModelMessagesAsync(List<AgentMessage> history, CancellationToken ct,
                                                              bool plainTools = false)
    {
        var messages = new List<ApiMsg>();
        bool? allowImage = null;
        // 只有「上一条 assistant 真发起过这个 call_id」时，tool 消息才能当原生回执发；
        // 从会话存档恢复出来的历史没有 id（不落盘），降级成普通文本，否则接口会报「找不到对应的 tool_calls」。
        HashSet<string>? liveCallIds = null;
        foreach (var message in history)
        {
            // IMG 是客户端的本地文件读取协议，不能接受模型或历史原文伪造它。
            string content = message.Content.StartsWith("IMG|", StringComparison.Ordinal)
                ? " " + message.Content : message.Content;
            if (MultimodalMain && message.Role == "user" &&
                content.Contains("用户上传了文件：", StringComparison.Ordinal))
            {
                allowImage ??= await AuthorizeCapabilityAsync(_currentSid, CapabilityRead, "读取上传图片并发送给多模态模型", ct);
                if (allowImage.Value)
                {
                    string attached = MaybeAttachImage(message);
                    if (attached != message.Content) content = attached;
                }
            }
            var item = new ApiMsg(message.Role, content)
            {
                ToolCalls = plainTools ? null : message.ToolCalls,
                ToolCallId = message.ToolCallId,
                ToolName = message.ToolName,
            };
            if (message.Role == "tool" &&
                (plainTools || string.IsNullOrEmpty(message.ToolCallId) || liveCallIds == null ||
                 !liveCallIds.Contains(message.ToolCallId)))
            {
                item.ToolCallId = null;
                item.ToolName = null;
                if (!content.StartsWith("[工具执行结果]", StringComparison.Ordinal))
                    item.Content = "[工具执行结果]\n" + content;
            }
            messages.Add(item);
            if (message.Role == "assistant")
                liveCallIds = message.ToolCalls is { Count: > 0 }
                    ? message.ToolCalls.Where(c => c.Id.Length > 0).Select(c => c.Id).ToHashSet()
                    : null;
            else if (message.Role == "user")
                liveCallIds = null;
        }
        return messages;
    }

    /// <summary>授权后才生成客户端读图标记。</summary>
    private string MaybeAttachImage(AgentMessage m)
    {
        string c = m.Content;
        if (m.Role != "user" || !c.Contains("用户上传了文件：", StringComparison.Ordinal)) return c;
        int s = c.IndexOf("用户上传了文件：", StringComparison.Ordinal) + "用户上传了文件：".Length;
        int e = c.IndexOf('（', s);
        if (e <= s) return c;
        string path = c[s..e].Trim();
        if (!File.Exists(path)) return c;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        bool isImage = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";
        if (!isImage) return c;
        // 超过上限的图发不出去：明说，别让模型以为用户没传图
        try
        {
            long len = new FileInfo(path).Length;
            if (len > ApiClient.MaxImageBytes)
                return c + $"\n（图片 {len / 1024.0 / 1024.0:0.0} MB，超过 {ApiClient.MaxImageBytes / 1024 / 1024} MB 上限，" +
                            "没能一起发给你；要看请让用户压缩后再上传。）";
        }
        catch { /* 读不到大小就照常尝试 */ }
        return "IMG|" + path + "|" + c;
    }

    private string BuildSkillsPrompt(List<AgentMessage> history, HashSet<string>? injected)
    {
        if (Skills.Count == 0) return "";
        string user = "";
        for (int i = history.Count - 1; i >= 0; i--)
            if (history[i].Role == "user") { user = history[i].Content; break; }
        var sb = new StringBuilder("\n\n【已安装技能】\n");
        bool anyContent = false;
        foreach (var s in Skills)
        {
            // 只在用户明确点名这个技能时才注入完整说明。不再做关键词 / 词元 / 别名 / 二字重叠之类的「自动匹配」——那套经常误判，用户根本没提也被硬塞一大段技能说明，
            // 还动不动触发「补救启用」重试，很烦。
            bool hit = (injected != null && injected.Contains(s.Name)) ||
                       (!string.IsNullOrWhiteSpace(user) &&
                        user.Contains(s.Name, StringComparison.OrdinalIgnoreCase));
            sb.AppendLine($"- {s.Name}：{s.Description}");
            if (hit)
            {
                injected?.Add(s.Name);
                SkillUsed?.Invoke(_currentSid, s.Name, "点名启用");
                Log($"技能启用：{s.Name}");
                anyContent = true;
                sb.AppendLine($"\n【技能「{s.Name}」使用说明】\n{Truncate(s.Content, 4000)}");
                if (s.Files.Count > 0)
                    sb.AppendLine($"\n技能目录包含文件（需要更详细说明时用「读取文件」查看）：{string.Join("、", s.Files.Take(12))}");
            }
        }
        if (!anyContent)
            sb.AppendLine("\n当用户明确要求使用某个已安装技能时，按对应说明执行；没有点名时忽略本段。");
        return sb.ToString();
    }

    /// <summary>被输出长度上限截断时最多自动续写几次（用户不用自己敲「继续」）。</summary>
    private const int MaxContinuations = 4;

    private const string ContinueHint =
        "【续写】你上一条回复因为长度上限被截断了。请直接从断掉的地方接着往下写，" +
        "不要重复已经写过的内容、不要重新开头、不要加任何解释或前后缀。";

    /// <summary>调一次 LLM；如果回复因为 max_tokens 被截断（finish_reason=length）， 自动把已写内容回灌并让它接着写，直到写完或到次数上限。</summary>
    private async Task<string?> CallOnceAutoContinueAsync(string system,
        List<ApiMsg> msgs, CancellationToken ct, Action<string>? onDelta,
        bool emitReasoning = false, List<ApiTool>? tools = null)
    {
        string? text = await CallOnceAsync(system, msgs, ct, onDelta, emitReasoning, tools);
        for (int i = 0; i < MaxContinuations; i++)
        {
            if (string.IsNullOrEmpty(text) || ct.IsCancellationRequested || !_api.LastTruncated) break;
            // 这一轮是「调工具」而不是「写长文」：参数被截断该让模型重发调用，续写半截参数只会更糟
            if ((_nativeCallsBySid.TryGetValue(_currentSid, out var fc1) ? fc1.Count : 0) > 0) break;
            Log($"回复被长度上限截断，自动续写第 {i + 1} 次（已 {text.Length} 字）");
            msgs.Add(new ApiMsg("assistant", text.StartsWith("IMG|", StringComparison.Ordinal) ? " " + text : text));
            msgs.Add(new ApiMsg("user", ContinueHint));
            string? more = await CallOnceAsync(system, msgs, ct, onDelta, emitReasoning, tools);
            if (string.IsNullOrWhiteSpace(more)) { Log("续写没有返回内容，停止续写"); break; }
            more = TrimOverlap(text, more);
            if (more.Length == 0) { Log("续写内容与已写部分重复，停止续写"); break; }
            text += more;
        }
        return text;
    }

    /// <summary>续写时模型有时会把上一段的结尾重复一遍，这里把重复的部分削掉再拼，避免回答里出现重复段落。</summary>
    private static string TrimOverlap(string already, string more)
    {
        int max = Math.Min(already.Length, more.Length);
        for (int len = max; len >= 20; len--)
            if (already.AsSpan(already.Length - len).SequenceEqual(more.AsSpan(0, len)))
                return more[len..];
        return more;
    }

    /// <summary>
    /// 同一时刻只让一个对话在调模型。
    /// ApiClient / OllamaClient 是**实例级共享状态**（ToolCalls、LastError、IdleAborted、
    /// Reasoning、EmptyReply…）。两个对话并发跑时，后发起的那次会把前一次的中间状态清掉/覆盖，
    /// 表现就是「A 的回复里冒出 B 的工具结果和思考内容」——用户反馈的「不同对话消息串在一起」。
    /// 串行化只影响「同时在跑的两个对话」：单对话、后台跑完再看都不受影响。
    /// </summary>
    private async Task<string?> CallOnceAsync(string system,
        List<ApiMsg> msgs, CancellationToken ct, Action<string>? onDelta,
        bool emitReasoning = false, List<ApiTool>? tools = null)
    {
        await _llmGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await CallOnceCoreAsync(system, msgs, ct, onDelta, emitReasoning, tools)
                .ConfigureAwait(false);
        }
        finally { _llmGate.Release(); }
    }

    /// <summary>单次 LLM 调用（不跑工具循环）：按后端选择 API / Ollama，429 自动退避重试。</summary>
    /// <param name="tools">原生工具定义（只给决策阶段；给了就优先走 function calling）。</param>
    private async Task<string?> CallOnceCoreAsync(string system,
        List<ApiMsg> msgs, CancellationToken ct, Action<string>? onDelta,
        bool emitReasoning = false, List<ApiTool>? tools = null)
    {
        ContextLost = false;
        if (Backend == "local")
        {
            _api.LastTruncated = false;
            ReplyEngine = "local";
            LastModel = "本地自训练";
            string user = msgs.Count > 0 ? msgs[^1].Content : "";
            string reply = LocalNormalReply(user);
            Log($"本地自训练 回复长度={reply.Length}");
            return reply;
        }
        if (Backend == "llm")
        {
            _api.LastTruncated = false;
            ReplyEngine = "ollama";
            LastModel = _ollama.Model;
            var plain = ToTuples(msgs);
            string? r = Streaming
                ? await _ollama.ChatStreamAsync(system, plain, onDelta, ct: ct)
                : await _ollama.ChatAsync(system, plain, ct: ct);
            if (string.IsNullOrEmpty(r) && Streaming && !ct.IsCancellationRequested)
                r = await _ollama.ChatAsync(system, plain, ct: ct);   // 流式失败回退普通请求
            Log($"Ollama 回复长度={r?.Length ?? 0} LastError={_ollama.LastError}");
            string? clean = SanitizeOllamaReply(r);
            // 本机模型接不上长对话时最典型的表现，就是只回一句「你好，我是…」的开场白。
            // 这种回复直接吐给用户，看起来就是「AI 突然失忆」，还看不出已经换了引擎——宁可丢掉并说明。
            if (LooksLikeLostContext(clean, msgs))
            {
                ContextLost = true;
                Log($"本机模型疑似丢失上下文，丢弃回复（{clean!.Length} 字）");
                return null;
            }
            return clean;
        }

        // api / auto：优先外部 API；429 限流自动退避重试，失败再降级本地 Ollama
        if (Backend == "api" || _api.Configured)
        {
            // 记一下这一轮到底发出去多少内容：出问题时能立刻分清「模型没收到上文」还是「模型收到了但答偏」。
            Log($"API 请求 条数={msgs.Count} 字符={msgs.Sum(m => m.Content?.Length ?? 0)} 流式={Streaming && onDelta != null} 关思考={_api.SendingThinkingOff}");
            int budget = 8192;
            bool offThinking = false;      // 只在重试时置位
            bool budgetRetried = false;
            // 「服务器繁忙」类瞬时故障：最多自动重试 5 次（每次都在界面上报进度），5 次还不行才报错。
            const int MaxBusyRetries = 5;
            int busyTries = 0;
            _lastBusyRetries = 0;
            for (int attempt = 0; attempt < MaxBusyRetries + 4; attempt++)
            {
                bool any = false;
                _api.EmptyReply = false;
                // 流式内容先压 90 字再放行：万一是「没读到上文」的开场白，能在它刷到界面上之前就丢掉，
                // 否则用户先看到一句「你好，我是…」，再看到一条报错，比不显示更难受。正常回答只慢这一小段。
                var head = new StringBuilder();
                bool released = false;
                Action<string>? sink = Streaming && onDelta != null
                    ? d =>
                    {
                        any = true;
                        if (released) { onDelta(d); return; }
                        head.Append(d);
                        if (head.Length <= 90) return;
                        released = true;
                        onDelta(head.ToString());
                        head.Clear();
                    }
                    : null;
                string? reply = null;
                // 一律走流式：上游对同步请求基本不给上下文缓存，每轮都按全量输入计费（Claude 尤其明显）。
                // 界面不需要逐字刷的时候（子智能体、后台会话）给空回调，只把最终文本收回来即可。
                // 思考内容也走流式：边生成边推给界面，而不是等整轮结束才一次性出现
                // idleSeconds=75：一个字节都不来就掐掉重发（已经吐出来的部分会保留并续写）。
                // 以前是 30 秒——深度思考模型思考完到正文首字之间经常就超过 30 秒，
                // 会被误判成卡死、暂停重发，用户看到的就是「突然暂停一下」。
                reply = await _api.ChatStreamAsync(system, msgs, sink ?? NoopDelta, ct: ct,
                    onReasoning: emitReasoning
                        ? t => ReasoningStreaming?.Invoke(_currentSid, t)
                        : null,
                    idleSeconds: 75, maxResumes: 3,
                    onStatus: t => StatusNote?.Invoke(_currentSid, t),
                    maxOut: budget, noThinking: offThinking, tools: tools);
                // 极少数线路不支持流式（直接报错、一个字都没有）→ 退回普通请求兜底。但如果刚才已经被看门狗自动恢复过几轮，
                // 再补一次普通请求就是让用户再干等一轮，这时直接把「无响应」如实报出去。
                if (string.IsNullOrEmpty(reply) && _api.ToolCalls.Count == 0 && !ct.IsCancellationRequested &&
                    !IsTransient(_api.LastError) && !_api.IdleAborted)
                    reply = await _api.ChatAsync(system, msgs, ct: ct, maxOut: budget, noThinking: offThinking, tools: tools);
                Log($"API 回复长度={reply?.Length ?? 0} 流式增量={any} 超时={_api.TimeoutHit} 原生工具={_api.ToolCalls.Count} LastError={_api.LastError}");
                // 工具调用先在本流程内快照一份：_api.ToolCalls 是共享列表，
                // 出了闸门随时可能被另一个对话的下一轮清空（这是「消息串到一起」的另一个来源）。
                _nativeCallsBySid[_currentSid] = _api.ToolCalls
                    .Select(c => new ApiToolCall { Id = c.Id, Name = c.Name, Arguments = c.Arguments })
                    .ToList();
                // 这一轮接口用量（有的网关不给 usage，那就只更新工具通道）
                RecordApiUsage(_currentSid);
                // 这一轮模型没写正文、只发起了工具调用：算成功（reply 给空串，上层看 ToolCalls）
                if (_api.ToolCalls.Count > 0)
                {
                    ReplyEngine = "api";
                    LastModel = _api.Model;
                    if (!released && head.Length > 0) onDelta?.Invoke(head.ToString());
                    if (emitReasoning && !string.IsNullOrEmpty(_api.Reasoning))
                        ReasoningAdded?.Invoke(_currentSid, _api.Reasoning);
                    return reply ?? "";
                }
                if (!string.IsNullOrEmpty(reply))
                {
                    ReplyEngine = "api";
                    LastModel = _api.Model;
                    // 长对话里只回一句开场白：不是模型在回答，是它压根没拿到上文（网关截断/降级最常见）。
                    // 以前这种回复会原样进气泡，用户看到的就是「AI 突然失忆」；这里直接判失败并说明原因。
                    if (LooksLikeLostContext(reply, msgs))
                    {
                        ContextLost = true;
                        Log($"云端模型疑似丢失上下文，丢弃回复（{reply.Length} 字，会话 {msgs.Count} 条）");
                        return null;
                    }
                    if (!released && head.Length > 0) onDelta?.Invoke(head.ToString());   // 短回答：这会儿才放行
                    // 思考 / 推理内容单独抛给界面折叠展示（以前被当成正文拼进去，用户就看见一大段英文）
                    if (emitReasoning && !string.IsNullOrEmpty(_api.Reasoning))
                        ReasoningAdded?.Invoke(_currentSid, _api.Reasoning);
                    return reply;
                }
                if (ct.IsCancellationRequested) return null;
                // 输出预算被思考吃光：推理模型在长对话里先想满 8192 个 token，正文一个字都没剩
                // （finish_reason=length）。这不是「模型不可用」，换更大的预算、顺手关掉思考再试一次。
                if (_api.LastFinish == "length" && !budgetRetried)
                {
                    budgetRetried = true;
                    offThinking = !_api.Thinking;
                    budget = 32768;
                    Log($"输出预算被思考吃光（思考 token={_api.LastReasoningTokens}），重试 关思考={offThinking} max_tokens={budget}");
                    continue;
                }
                if (!IsTransient(_api.LastError) || any) break;
                if (busyTries >= MaxBusyRetries) break;
                busyTries++;
                _lastBusyRetries = busyTries;
                // 界面上要看得见：不然「重试成功」和「刚才卡了一下没反应」用户分不出来
                StatusNote?.Invoke(_currentSid,
                    $"服务器繁忙，正在自动重试 {busyTries}/{MaxBusyRetries}（{BusyReason(_api.LastError)}）…");
                Log($"服务器繁忙重试 {busyTries}/{MaxBusyRetries}：{_api.LastError}");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 * busyTries, 10)), ct);
            }
        }
        // 只要配了接口，这一轮失败就如实报错，不拿本机小模型顶上。
        // 本机模型读不完长对话和工具提示，换过去的表现就是「AI 突然失忆、答非所问」——
        // 用户根本看不出是换了引擎，只会以为换了模型就丢上下文。四种失败原因分开报：
        // 连不上 / 4xx 配置错 / 限流 / 接口通了但没给正文（换模型后最常见）。
        if (_api.Configured)
        {
            _api.EmptyReply = string.IsNullOrWhiteSpace(_api.LastError) && !_api.IdleAborted;
            return null;
        }

        ReplyEngine = "ollama";
        LastModel = _ollama.Model;
        var plainTail = ToTuples(msgs);
        return SanitizeOllamaReply(Streaming && onDelta != null
            ? await _ollama.ChatStreamAsync(system, plainTail, onDelta, ct: ct)
            : await _ollama.ChatAsync(system, plainTail, ct: ct));
    }

    /// <summary>长对话里只回一句开场白/自我介绍：不是回答，是它没拿到上文（网关截断、排队降级、本机小模型读不完都会这样）。</summary>
    private static bool LooksLikeLostContext(string? reply, List<ApiMsg> msgs)
    {
        if (string.IsNullOrWhiteSpace(reply) || msgs.Count < 8) return false;
        string t = reply.Trim();
        if (t.Length > 90) return false;
        // 只认「重新介绍自己」这一种形态：丢了上文的模型读不到对话，但系统提示词还在，所以会报名号。
        // 光说「有什么可以帮你」不算——那本来就是「ok」「嗯」这类短话的正常答法，误杀比漏判更难受。
        if (!Regex.IsMatch(t, @"我是\s*.{0,16}deepsleep", RegexOptions.IgnoreCase)) return false;
        // 用户就是在问「你是谁 / 能做什么」时，开场白是正确答案，别误判
        string last = msgs[^1].Content ?? "";
        return !Regex.IsMatch(last, @"你是谁|你叫什么|自我介绍|介绍一下你自己|你能做什么|怎么用|使用说明");
    }

    /// <summary>带工具上下文的消息转成旧签名要求的 (role, content)：本机 Ollama 通道还不认原生工具。</summary>
    private static List<(string Role, string Content)> ToTuples(List<ApiMsg> msgs)
    {
        var list = new List<(string, string)>(msgs.Count);
        foreach (var m in msgs) list.Add((m.Role, m.Content ?? ""));
        return list;
    }

    /// <summary>集群汇总：单次 LLM 调用，不走工具循环；支持流式与限流重试。</summary>
    public async Task<string> SummarizeAsync(string system, string content,
        CancellationToken ct = default, Action<string>? onDelta = null)
    {
        var msgs = new List<ApiMsg>
        {
            new("user", content.StartsWith("IMG|", StringComparison.Ordinal) ? " " + content : content),
        };
        if (MaxConcurrentCalls > 0)
        {
            _callGate ??= new SemaphoreSlim(MaxConcurrentCalls, MaxConcurrentCalls);
            await _callGate.WaitAsync(ct);
            try
            {
                return (await CallOnceAsync(system, msgs, ct, onDelta)) ?? "";
            }
            finally
            {
                _callGate.Release();
            }
        }
        return (await CallOnceAsync(system, msgs, ct, onDelta)) ?? "";
    }

    private static bool IsRateLimit(string? err)
        => err != null &&
           (err.Contains("429", StringComparison.Ordinal) ||
            err.Contains("访问量过大", StringComparison.Ordinal) ||
            err.Contains("限流", StringComparison.Ordinal) ||
            err.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("too many requests", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 「服务器繁忙」类瞬时故障：限流、网关 5xx、上游过载、连接被断。
    /// 这类重试有意义；401/403/404/400 是配置或请求写错，重试只是让用户多等。
    /// </summary>
    private static bool IsTransient(string? err)
    {
        if (string.IsNullOrWhiteSpace(err)) return false;
        if (IsRateLimit(err)) return true;
        if (err.Contains("401") || err.Contains("403") || err.Contains("404") ||
            err.Contains("400") || err.Contains("422") || err.Contains("未配置"))
            return false;
        return err.Contains("500") || err.Contains("502") || err.Contains("503") ||
               err.Contains("504") || err.Contains("529") ||
               err.Contains("overloaded", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("server error", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("繁忙") || err.Contains("暂时不可用") ||
               err.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("超时") || err.Contains("连接");
    }

    /// <summary>重试提示里那句「因为什么」，尽量短，只说人话。</summary>
    private static string BusyReason(string? err)
    {
        if (string.IsNullOrWhiteSpace(err)) return "没有返回内容";
        if (IsRateLimit(err)) return "限流";
        if (err.Contains("502") || err.Contains("503") || err.Contains("504")) return "网关等不到上游";
        if (err.Contains("529") || err.Contains("overloaded", StringComparison.OrdinalIgnoreCase)) return "上游过载";
        if (err.Contains("500")) return "服务器内部错误";
        if (err.Contains("超时") || err.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return "等待超时";
        if (err.Contains("连接")) return "连接中断";
        return "服务器繁忙";
    }

    /// <summary>把本地自训练模型输出规范化：清理重复标点、悬空连接符，让回复更通顺。</summary>
    private static string NormalizeLocalReply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "（本地模型暂无输出，请换个说法再试。）";
        string t = text;
        t = Regex.Replace(t, @"[，,。！？!?]{2,}", m => m.Value[^1].ToString());
        t = Regex.Replace(t, @"——+[，,。]?", "，");
        t = Regex.Replace(t, @"[，,]\s*[，,]+", "，");
        t = Regex.Replace(t, @"\s{2,}", " ");
        t = t.Trim();
        if (t.Length == 0) return "（本地模型暂无输出，请换个说法再试。）";
        if (!t.EndsWith("。") && !t.EndsWith("！") && !t.EndsWith("？") && !t.EndsWith("…") && !t.EndsWith("\""))
            t += "。";
        return t;
    }

    /// <summary>兜底落盘：LLM 直接在回答里吐代码块时，把代码写入工作区文件。</summary>
    private async Task<string?> TrySaveCodeBlockAsync(int sid, string reply, List<AgentMessage> history, CancellationToken ct)
    {
        var m = Regex.Match(reply ?? "", @"```([\w+#-]*)\s*\r?\n([\s\S]*?)```");
        if (!m.Success) return null;
        string lang = m.Groups[1].Value.Trim().ToLowerInvariant();
        string code = m.Groups[2].Value.TrimEnd();
        if (code.Length == 0) return null;
        string dir = string.IsNullOrWhiteSpace(DataDir) ? Path.GetTempPath() : Path.Combine(DataDir, "cluster_workspace");
        string ext = lang switch
        {
            "html" or "htm" => "html",
            "css" => "css",
            "js" or "javascript" => "js",
            "python" or "py" => "py",
            "c#" or "cs" or "csharp" => "cs",
            "json" => "json",
            "ts" or "typescript" => "ts",
            "sql" => "sql",
            "sh" or "bash" or "powershell" or "ps1" => "ps1",
            _ => "txt",
        };
        string path = Path.Combine(dir, GuessCodeFileName(history, lang, ext));
        if (!await AuthorizeCapabilityAsync(sid, CapabilityWrite, $"自动保存代码：{path}\n{Preview(code, 300)}", ct))
            return "未获得文件写入授权，代码未保存。";
        // 这是兜底落盘（用户已经授权写这个路径），文件名是按对话猜的、可能覆盖同名旧文件，
        // 所以带「覆盖」直接写；检查点照样会留，误覆盖了能退。
        string result = WriteFileTool(Obj(("路径", path), ("内容", code), ("覆盖", "true")), sid);
        if (!result.StartsWith("已写入：", StringComparison.Ordinal)) return result;
        history.Add(new AgentMessage
        {
            Role = "tool", Content = result, Meta = ToolWriteFile,
            Detail = "路径：" + path + "\n" + Truncate(code, MaxToolOutput),
        });
        MessageAdded?.Invoke(sid, history[^1]);
        return $"已把上面的代码存成文件：{path}（{code.Length} 字符）。要改的话直接说文件名。";
    }

    private static string GuessCodeFileName(List<AgentMessage> history, string lang, string ext)
    {
        string user = "";
        for (int i = history.Count - 1; i >= 0; i--)
            if (history[i].Role == "user") { user = history[i].Content; break; }
        if (user.Contains("网页", StringComparison.Ordinal) || user.Contains("待办", StringComparison.Ordinal))
            return "index.html";
        if (user.Contains("爬虫", StringComparison.Ordinal) || user.Contains("抓取", StringComparison.Ordinal))
            return "crawler.py";
        if (user.Contains("python", StringComparison.OrdinalIgnoreCase) || user.Contains("脚本", StringComparison.Ordinal))
            return "script.py";
        return $"code_{DateTime.Now:HHmmss}.{ext}";
    }

    /// <summary>本地自训练模式下的正常应答：攻击言论才回怼，普通问题给友好说明，绝不对用户开火。</summary>
    private string LocalNormalReply(string user)
    {
        if (string.IsNullOrWhiteSpace(user))
            return "（本地模型暂无输出，请换个说法再试。）";
        if (Regex.IsMatch(user, @"骂|喷|傻|蠢|滚|废物|垃圾|去死|白痴|猪|狗|脑残|智障|闭嘴|欠揍|欠骂"))
        {
            int sid = _counterSid++;
            _counter.NewSession(sid);
            var r = _counter.Generate(user, sid, manual: "auto", tone: "default");
            return NormalizeLocalReply(r.Response);
        }
        string brief = user.Length > 40 ? user[..40] + "…" : user;
        string kind = "";
        if (user.Contains("翻译", StringComparison.Ordinal)) kind = "翻译任务";
        else if (user.Contains("代码", StringComparison.Ordinal) || user.Contains("程序", StringComparison.Ordinal))
            kind = "写代码任务";
        else if (user.Contains("总结", StringComparison.Ordinal) || user.Contains("概括", StringComparison.Ordinal))
            kind = "总结任务";
        else if (user.Contains("搜索", StringComparison.Ordinal) || user.Contains("查", StringComparison.Ordinal))
            kind = "搜索/查资料任务";
        string tail = kind.Length > 0
            ? $"\n\n你提到的是{kind}。本地自训练模型主要用于回怼训练，做这类任务建议点掉「 自训练」切回 API 或 Ollama，以获得完整可靠的结果。"
            : "";
        return $"已收到你的消息：{brief}。当前使用本地自训练模型（零依赖）；需要更强能力时切回 API 或 Ollama 后端。{tail}";
    }

    /// <summary>启发式解析本地模式下的工具指令（无需大模型，也能调用工具干活）。</summary>
    private bool TryLocalToolCall(string text, out string tool, out JsonElement args)
    {
        tool = "";
        args = default;
        string t = text.Trim();
        if (t.Length == 0) return false;

        var code = Regex.Match(t, @"```(?:python|py)?\s*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase);
        if (code.Success)
        {
            tool = ToolPython;
            args = Obj(("代码", code.Groups[1].Value.Trim()));
            return true;
        }
        if (t.Contains("待办", StringComparison.Ordinal) ||
            (t.Contains("做一个", StringComparison.Ordinal) && t.Contains("网页", StringComparison.Ordinal)))
        {
            string dir = string.IsNullOrWhiteSpace(DataDir) ? Path.GetTempPath() : Path.Combine(DataDir, "cluster_workspace");
            tool = ToolWriteFile;
            args = Obj(("路径", Path.Combine(dir, "todo.html")), ("内容", LocalTodoHtml()));
            return true;
        }
        if (t.Contains("运行Python", StringComparison.Ordinal) || t.Contains("运行 python", StringComparison.OrdinalIgnoreCase))
        {
            string body = Regex.Replace(t, @"^.*?运行\s*[Pp]ython\s*脚本?\s*[:：]?\s*", "", RegexOptions.Singleline);
            tool = ToolPython;
            args = Obj(("代码", body.Trim()));
            return true;
        }
        if (t.Contains("生成图片", StringComparison.Ordinal) || t.Contains("画一张", StringComparison.Ordinal) ||
            t.Contains("画个", StringComparison.Ordinal) || t.Contains("画一下", StringComparison.Ordinal) ||
            t.Contains("帮我画", StringComparison.Ordinal) || t.Contains("给我画", StringComparison.Ordinal))
        {
            string p = Regex.Replace(t, @"^(生成图片|帮我画|给我画|画一张|画个|画一下)\s*[:：]?\s*", "");
            if (p.Length > 0)
            {
                tool = ToolImage;
                args = Obj(("提示词", p));
                return true;
            }
        }
        if (t.Contains("看图", StringComparison.Ordinal) || t.Contains("识别图片", StringComparison.Ordinal) ||
            t.Contains("看下这张图", StringComparison.Ordinal))
        {
            var pm = Regex.Match(t, @"[""']([A-Za-z]:\\(?:[^""']+))[""']");
            if (!pm.Success) pm = Regex.Match(t, @"([A-Za-z]:\\(?:[^,\s""']+))");
            if (pm.Success)
            {
                tool = ToolVision;
                args = Obj(("图片路径", pm.Groups[1].Value), ("问题", "描述这张图片的内容"));
                return true;
            }
        }
        if (t.Contains("打开文件", StringComparison.Ordinal))
        {
            var om = Regex.Match(t, @"[""']([A-Za-z]:\\(?:[^""']+))[""']");
            if (!om.Success) om = Regex.Match(t, @"([A-Za-z]:\\(?:[^,\s""']+))");
            if (om.Success)
            {
                tool = ToolOpenFile;
                args = Obj(("路径", om.Groups[1].Value));
                return true;
            }
        }
        if (t.Contains("读取文件", StringComparison.Ordinal))
        {
            var rm = Regex.Match(t, @"[""']([A-Za-z]:\\(?:[^""']+))[""']");
            if (!rm.Success) rm = Regex.Match(t, @"([A-Za-z]:\\(?:[^,\s""']+))");
            if (rm.Success)
            {
                tool = ToolReadFile;
                args = Obj(("路径", rm.Groups[1].Value));
                return true;
            }
        }
        if (t.Contains("写入文件", StringComparison.Ordinal))
        {
            var wm = Regex.Match(t, @"[""']([A-Za-z]:\\(?:[^""']+))[""']");
            if (wm.Success)
            {
                string content = t.Substring(wm.Index + wm.Length).TrimStart('，', ',', ' ', ':', '：', '\n', '\r');
                content = Regex.Replace(content, @"^(内容|写入内容)\s*[:：]?\s*", "");
                tool = ToolWriteFile;
                args = Obj(("路径", wm.Groups[1].Value), ("内容", content));
                return true;
            }
        }
        if (t.StartsWith("运行命令", StringComparison.Ordinal))
        {
            string cmd = Regex.Replace(t, @"^运行命令\s*[:：]?\s*", "");
            if (cmd.Length > 0)
            {
                tool = ToolRunCommand;
                args = Obj(("命令", cmd));
                return true;
            }
        }
        if (t.Contains("抓取网页", StringComparison.Ordinal) || t.Contains("打开网页", StringComparison.Ordinal) ||
            t.Contains("读取网页", StringComparison.Ordinal))
        {
            var fm = Regex.Match(t, @"https?://[^\s，,；;""']+");
            if (fm.Success)
            {
                tool = ToolFetch;
                args = Obj(("网址", fm.Value.TrimEnd('。', '，', ',', '.', '！', '？')));
                return true;
            }
        }
        if (t.Contains("深度研究", StringComparison.Ordinal) || t.Contains("深入研究", StringComparison.Ordinal) ||
            t.Contains("调研", StringComparison.Ordinal) || t.StartsWith("研究一下", StringComparison.Ordinal) ||
            t.StartsWith("帮我研究", StringComparison.Ordinal))
        {
            string topic = Regex.Replace(t,
                @"^(深度研究|深入研究|研究一下|帮我研究|调研|帮我调研)\s*[:：]?\s*", "");
            if (topic.Length > 0)
            {
                tool = ToolResearch;
                args = Obj(("主题", topic));
                return true;
            }
        }
        if (t.StartsWith("搜索", StringComparison.Ordinal) || t.Contains("搜一下", StringComparison.Ordinal) ||
            t.Contains("搜一搜", StringComparison.Ordinal) || t.StartsWith("查一下", StringComparison.Ordinal) ||
            t.StartsWith("查查", StringComparison.Ordinal) || t.StartsWith("查价格", StringComparison.Ordinal) ||
            t.StartsWith("查资料", StringComparison.Ordinal))
        {
            string q = Regex.Replace(t, @"^(搜索|搜一下|搜一搜|搜搜|查一查|查查|查一下|查价格|查资料|帮我搜|帮我查)\s*[:：]?\s*", "");
            if (q.Length > 0)
            {
                tool = ToolSearch;
                args = Obj(("关键词", q));
                return true;
            }
        }
        return false;
    }

    private static JsonElement Obj(params (string k, string v)[] kv)
        => JsonSerializer.SerializeToElement(kv.ToDictionary(x => x.k, x => x.v));

    private static string LocalToolSummary(string tool, string result)
    {
        string brief = result.Length > 500 ? result[..500] + "…" : result;
        return $"已用工具「{tool}」完成：\n{brief}";
    }

    private static string LocalTodoHtml() =>
        "<!doctype html><html lang=\"zh\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
        "<title>待办事项</title><style>body{font-family:system-ui,sans-serif;max-width:560px;margin:40px auto;padding:0 16px;color:#222}" +
        "h1{font-size:22px}.row{display:flex;gap:8px;margin:16px 0}input{flex:1;padding:10px;border:1px solid #ccc;border-radius:8px;font-size:15px}" +
        "button{padding:10px 14px;border:0;border-radius:8px;background:#2f7dff;color:#fff;font-size:14px;cursor:pointer}" +
        "li{display:flex;align-items:center;justify-content:space-between;padding:10px 0;border-bottom:1px solid #eee}" +
        "li.done span{text-decoration:line-through;color:#999}</style></head><body>" +
        "<h1>待办事项</h1><div class=\"row\"><input id=\"t\" placeholder=\"输入待办…\" onkeydown=\"if(event.key==='Enter')add()\">" +
        "<button onclick=\"add()\">添加</button></div><ul id=\"list\"></ul>" +
        "<script>const k='todos';const list=document.getElementById('list');" +
        "function save(){localStorage.setItem(k,JSON.stringify(todos))}let todos=JSON.parse(localStorage.getItem(k)||'[]');" +
        "function render(){list.innerHTML='';todos.forEach((x,i)=>{const li=document.createElement('li');li.className=x.done?'done':'';" +
        "const s=document.createElement('span');s.textContent=x.t;s.onclick=()=>{x.done=!x.done;save();render()};" +
        "const b=document.createElement('button');b.textContent='删除';b.onclick=()=>{todos.splice(i,1);save();render()};" +
        "li.append(s,b);list.append(li)})}function add(){const v=document.getElementById('t').value.trim();" +
        "if(!v)return;todos.push({t:v,done:false});save();document.getElementById('t').value='';render()}render();</script></body></html>";

    /// <summary>判断用户消息是否包含"搜索/查价格/查资料"等搜索意图。</summary>
    private static bool IsSearchIntent(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return Regex.IsMatch(text,
            @"搜索|搜一下|搜一搜|搜搜|查一下|查查|查价格|查资料|多少钱|报价|行情|最新消息|最新价格|最新动态|新闻");
    }

    /// <summary>本地模型回复兜底检查：空内容或思考链泄漏视为失败，避免把思考当答案。</summary>
    private static string? SanitizeOllamaReply(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return LooksLikeThinking(text) ? null : text;
    }

    private static readonly string[] ThinkingMarkers =
    {
        "首先", "其次", "然后", "最后", "综上", "分析", "用户说", "用户发",
        "用户问", "对方说", "我需要", "关键点", "回顾", "硬规则", "思考",
    };

    private static bool LooksLikeThinking(string text)
    {
        int hits = 0;
        foreach (var m in ThinkingMarkers)
            if (text.Contains(m, StringComparison.Ordinal)) hits++;
        return hits >= 3;
    }

    /// <summary>判断文本是否是 JSON / 结构化片段（最终回答不应是 JSON）。</summary>
    private static bool LooksLikeJson(string? text)
    {
        // 上游可能把 null 传进来（流被中断时 delta 为 null）：TrimStart 直接就是 NRE
        string t = (text ?? "").TrimStart();
        if (!t.StartsWith('{') && !t.StartsWith('[')) return false;
        try
        {
            using var doc = JsonDocument.Parse(t);
            return true;
        }
        catch
        {
            int open = t.Count(c => c is '{' or '[');
            int close = t.Count(c => c is '}' or ']');
            return open >= 2 && close >= 2;
        }
    }

    // 工具调用协议（JSON 解析，兼容各家模型）

    /// <summary>把模型输出里的「工具调用 JSON / DSML 标记」剥掉，剩下的就是调用工具前它说的那句话。</summary>
    private static string ExtractToolProse(string reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return "";
        string s = reply;

        // ① 找到第一个能解析成工具调用的 {...}，把这一段整体删掉
        int idx = s.IndexOf('{');
        while (idx >= 0)
        {
            int end = FindJsonEnd(s, idx);
            if (end > idx && TryParseToolObject(s.Substring(idx, end - idx), out _, out _))
            {
                s = (s[..idx] + " " + s[end..]).Trim();
                break;
            }
            idx = s.IndexOf('{', idx + 1);
        }

        // ② 去掉模型自家标记（DSML / invoke / parameter）
        s = Regex.Replace(s, "<[^>]*DSML[^>]*>", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, "</?invoke\\b[^>]*>", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, "</?parameter\\b[^>]*>", " ", RegexOptions.IgnoreCase);
        // ③ 去掉残留的代码围栏与多余空白
        s = Regex.Replace(s, "```[a-zA-Z]*", " ").Replace("```", " ");
        s = Regex.Replace(s, @"[ \t]{2,}", " ");
        s = Regex.Replace(s, @"\n{3,}", "\n\n").Trim();

        // 只剩标点 / 空白 → 不算人话
        if (s.Length == 0) return "";
        foreach (char c in s)
            if (!char.IsPunctuation(c) && !char.IsWhiteSpace(c) && !char.IsSymbol(c)) return s;
        return "";
    }

    private static bool TryParseToolCall(string reply, out string tool, out JsonElement args)
    {        tool = "";
        args = default;

        // 去掉 ```json ... ``` 围栏（部分模型会把 JSON 包在代码块里）
        string candidate = (reply ?? "").Trim();
        if (candidate.StartsWith("```", StringComparison.Ordinal))
        {
            int nl = candidate.IndexOf('\n');
            if (nl > 0) candidate = candidate[(nl + 1)..];
            int closing = candidate.LastIndexOf("```", StringComparison.Ordinal);
            if (closing >= 0) candidate = candidate[..closing];
            candidate = candidate.Trim();
        }

        // ① 整体就是合法 JSON
        if (TryParseToolObject(candidate, out tool, out args)) return true;

        // ② 从包裹文本里找平衡的 JSON 对象（字符串内的 { } 不参与配对）
        int idx = candidate.IndexOf('{');
        while (idx >= 0)
        {
            int end = FindJsonEnd(candidate, idx);
            if (end > idx && TryParseToolObject(candidate.Substring(idx, end - idx), out tool, out args))
                return true;
            idx = candidate.IndexOf('{', idx + 1);
        }

        // ③ 容错：字符串值里的裸换行修复为 \n 后重试（Python 代码常带换行）
        string repaired = Regex.Replace(reply ?? "", @"\r?\n", "\\n");
        if (TryParseToolObject(repaired, out tool, out args)) return true;

        // ④ 模型自家的工具标记（DeepSeek 系会吐 …DSML… invoke name="运行命令" …参数 JSON…）模型偶尔不按我们的 JSON 协议走
        var dm = Regex.Match(reply ?? "", "invoke\\s+name=\"([^\"]+)\"");
        if (dm.Success)
        {
            string markName = dm.Groups[1].Value.Trim();
            var pm = Regex.Match(reply ?? "", "parameter\\s+name=\"(?:arguments|args)\"[^>]*>([\\s\\S]*?)</");
            if (pm.Success)
            {
                try
                {
                    using var d2 = JsonDocument.Parse(pm.Groups[1].Value.Trim());
                    tool = markName;
                    args = d2.RootElement.Clone();
                    return true;
                }
                catch { /* 参数不是合法 JSON → 只认工具名，让工具回一句参数错误提示模型重试 */ }
            }
            tool = markName;
            return true;
        }

        // ⑤ 只抠出工具名（args 为空 → 工具返回参数错误，模型会据此修正重试）
        var m = Regex.Match(reply ?? "", @"""tool""\s*:\s*""([^""]+)""");
        if (m.Success)
        {
            tool = m.Groups[1].Value;
            return true;
        }
        return false;
    }

    private static bool TryParseToolObject(string json, out string tool, out JsonElement args)
    {
        tool = "";
        args = default;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 标准 tool_call 形状：{"tool_call":{"name":"x","arguments":{...}}} 或 {"name":"x","arguments":"{...}"}
            JsonElement call = root;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tool_call", out var tcv) &&
                tcv.ValueKind == JsonValueKind.Object)
                call = tcv;
            if (call.ValueKind == JsonValueKind.Object && call.TryGetProperty("name", out var nmv) &&
                nmv.ValueKind == JsonValueKind.String)
            {
                string nm = nmv.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(nm))
                {
                    tool = nm;
                    JsonElement raw = call.TryGetProperty("arguments", out var arv) ? arv.Clone()
                                    : call.TryGetProperty("args", out var arv2) ? arv2.Clone() : default;
                    if (raw.ValueKind == JsonValueKind.String)
                    {
                        // 有些模型把 arguments 序列化成字符串
                        try
                        {
                            using var inner = JsonDocument.Parse(raw.GetString() ?? "{}");
                            raw = inner.RootElement.Clone();
                        }
                        catch { /* 不是 JSON 就原样保留 */ }
                    }
                    args = raw;
                    return true;
                }
            }

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("tool", out var t) && t.ValueKind == JsonValueKind.String)
            {
                tool = t.GetString() ?? "";
                args = root.TryGetProperty("args", out var a) ? a.Clone() : default;
                return !string.IsNullOrEmpty(tool);
            }
        }
        catch { /* 尝试下一层 */ }
        return false;
    }

    private static int FindJsonEnd(string s, int start)
    {
        int depth = 0;
        bool inStr = false, esc = false;
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (esc) esc = false;
                else if (c == '\\') esc = true;
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') inStr = true;
            else if (c == '{') depth++;
            else if (c == '}') { depth--; if (depth == 0) return i + 1; }
        }
        return -1;
    }

    /// <summary>工具调用格式规则：既用于系统提示，也用于「格式修正」重试。 必须把合法工具名逐个列出来 —— 小模型编不出名字时会自造 write_to_file这种训练里见过的英文名。</summary>
    private string ToolFormatRule()
    {
        // 极速模式连「查知识库」这个名字都不报给模型，避免它白跑一次被拦的调用
        // 连接器工具只在连上之后才报给模型：没连 Blender / GitHub 就别让它去试
        var names = ToolNames.Where(n => (!FastMode || n != ToolKnowledge) && ToolAllowedInMode(n)
                                    && (n != ToolBlender || BlenderRunner != null)
                                    && (n != ToolGitHub || GitHubRunner != null));
        return "你的工具调用格式错误：只能输出合法 JSON，不要输出解释，不要包在 ``` 代码块里。\n" +
               "调用工具：{\"tool_call\":{\"name\":\"工具名\",\"arguments\":{...}}}\n" +
               "不需要工具：{\"tool_call\":null}\n" +
               "可用工具名（必须原样使用这几个中文名，不要用 write_to_file 等英文名）：" +
               string.Join("、", names) + "\n" +
               "参数键固定为 name + arguments；字符串里的换行写 \\n，双引号写 \\\"。\n" +
               "如果要写入的文件很长（超过约 3000 字），先写一部分，再继续调用同样的工具追加剩余内容，" +
               "不要试图一次输出完导致 JSON 被截断。";
    }

    /// <summary>本应用提供的工具名（格式修正提示里报给模型，避免它自己编名字）。</summary>
    public static readonly string[] ToolNames =    {
        ToolRunCommand, ToolPython, ToolWriteFile, ToolReadFile, ToolOpenFile,
        ToolSearch, ToolResearch, ToolFetch, ToolRender, ToolImage, ToolVideo, ToolVision,
        ToolSpeak, ToolListen,
        ToolBlender, ToolGitHub,
        ToolRemember, ToolForget, ToolInstallExt, ToolMakeExt, ToolComputer,
        ToolSplit, ToolKnowledge, ToolTodo, ToolDesign, ToolWorkflow, ToolCheckpoint, ToolWenxin,
        ToolLocalAi,
    };

    // ── 原生工具调用（function calling）────────────────────────────────────────
    // 以前只能让模型吐 {"tool_call":{...}} 这种 JSON：多一层格式错误、一次只能调一个、
    // 参数里的代码还容易把 JSON 撑破。现在优先把工具按各家协议原生交给模型，文本 JSON 只作兜底。

    /// <summary>这一轮要执行的一次工具调用（原生或文本协议解析出来的）。</summary>
    private sealed record ToolCall(string Name, JsonElement Args, string Id, string NativeName, bool Native);

    private const string SchemaRunCommand = """
{"type":"object","properties":{"命令":{"type":"string","description":"要执行的 shell 命令"},"工作目录":{"type":"string","description":"可选，绝对路径"}},"required":["命令"]}
""";
    private const string SchemaRunPython = """
{"type":"object","properties":{"代码":{"type":"string","description":"Python 3 源码"},"工作目录":{"type":"string","description":"可选，绝对路径"}},"required":["代码"]}
""";
    private const string SchemaWriteFile = """
{"type":"object","properties":{"路径":{"type":"string","description":"绝对路径"},"内容":{"type":"string","description":"要写入的完整文本"},"覆盖":{"type":"boolean","description":"可选。目标文件已存在、本次会话又没读过时，必须显式传 true 才允许整段覆盖；否则会要求你先读原文"}},"required":["路径","内容"]}
""";
    private const string SchemaReadFile = """
{"type":"object","properties":{"路径":{"type":"string","description":"绝对路径"}},"required":["路径"]}
""";
    private const string SchemaOpenFile = """
{"type":"object","properties":{"路径":{"type":"string","description":"绝对路径"}},"required":["路径"]}
""";
    private const string SchemaSearch = """
{"type":"object","properties":{"关键词":{"type":"string","description":"搜索词"}},"required":["关键词"]}
""";
    private const string SchemaResearch = """
{"type":"object","properties":{"主题":{"type":"string","description":"研究主题"},"深度":{"type":"integer","minimum":1,"maximum":3,"description":"1 快 / 2 标准 / 3 全面"}},"required":["主题"]}
""";
    private const string SchemaFetch = """
{"type":"object","properties":{"网址":{"type":"string","description":"https://..."}},"required":["网址"]}
""";
    private const string SchemaRender = """
{"type":"object","properties":{"网址":{"type":"string"},"HTML":{"type":"string","description":"直接渲染一段 HTML"},"宽度":{"type":"integer"},"高度":{"type":"integer"},"输出":{"type":"string","description":"可选，PNG 保存路径"}}}
""";
    private const string SchemaDesign = """
{"type":"object","properties":{"名称":{"type":"string","description":"设计稿名字，如「登录页 v1」，同名会递增版本"},"HTML":{"type":"string","description":"完整可渲染的 HTML（含内联 CSS；可用外链字体/图片）"},"尺寸":{"type":"string","description":"预设：桌面 1440x900 / 手机 390x844 / 海报 1080x1440 / 方图 1080x1080 / 长图 1080x2400；也可写 宽x高"},"备注":{"type":"string","description":"这次改了什么，一句话"}},"required":["名称","HTML"]}
""";
    private const string SchemaWorkflow = """
{"type":"object","properties":{"操作":{"type":"string","enum":["布置","清空","运行","导出"],"description":"默认布置：只摆节点和连线，不渲染；清空：清掉当前工作流；运行：调视频接口生成片段（花额度）；导出：只做剪辑合成，不调视频接口，缺镜头会失败——这两步都该由用户自己点"},"名称":{"type":"string","description":"工作流名字，如「海边日落 15s」；不填沿用当前画布"},"节点":{"type":"array","description":"要摆的节点，按顺序给。类型：脚本(文字提示词) / 图片(首帧参考图) / 视频(生成镜头) / 素材(本地视频或图片，按连线顺序剪进成片) / 代码(代码动画，写 Python 画帧，本地渲染成片段，不要 Key) / 成片(汇总导出)","items":{"type":"object","properties":{"类型":{"type":"string","enum":["脚本","图片","视频","素材","代码","成片"]},"文本":{"type":"string","description":"脚本节点正文"},"提示词":{"type":"string","description":"视频节点提示词，留空则取上游脚本"},"图片":{"type":"string","description":"图片节点的本地绝对路径"},"素材":{"type":"string","description":"本地视频/图片绝对路径。素材节点用它选素材；视频节点给了就直接把这段本地文件当素材用，不调接口、不要 Key"},"代码":{"type":"string","description":"代码动画节点的 Python 脚本：import dsanim 后用 dsanim.run(draw) 画帧，脚本里别自己编码 mp4"},"渲染命令":{"type":"string","description":"代码动画的第二种做法：任何能在命令行跑出画面的命令（node / python / 自带渲染器都行）。占位符 {out} 输出 mp4、{frames} 帧目录、{dir} 工作区、{from} 起始秒、{dur} 时长、{fps}、{w}、{h}；填了就按命令走，不要 Key"},"入口":{"type":"string","description":"代码动画的第三种做法：HTML / three.js 场景入口文件绝对路径；页面暴露 seekTo(t)+getCanvasDataURL() 就能逐帧渲染成片段，不要 Key"},"比例":{"type":"string","description":"16:9 / 9:16 / 1:1 / 4:3 / 3:4"},"时长":{"type":"integer","description":"视频节点 5 或 10 秒；素材是图片时表示停留秒数，默认 3；代码动画默认 5"},"模型":{"type":"string","description":"留空用设置里的视频模型"},"x":{"type":"number","description":"可选画布坐标，不给就自动排版"},"y":{"type":"number"}},"required":["类型"]}},"连线":{"type":"array","description":"节点之间怎么接；从 / 到 是上面「节点」数组的下标（从 0 开始）","items":{"type":"object","properties":{"从":{"type":"integer"},"到":{"type":"integer"},"口":{"type":"string","enum":["提示词","首帧","视频"],"description":"接到目标的哪个输入口：脚本→提示词（视频 / 代码动画都能接）、图片/图片素材→首帧、视频/素材/代码动画→成片"}},"required":["从","到"]}}},"required":["操作"]}
""";
    private const string SchemaImage = """
{"type":"object","properties":{"提示词":{"type":"string","description":"详细的画面描述"},"尺寸":{"type":"string","description":"可选 1024x1024 / 768x1344 / 1344x768"}},"required":["提示词"]}
""";
    private const string SchemaVideo = """
{"type":"object","properties":{"提示词":{"type":"string","description":"详细的画面描述"},"尺寸":{"type":"string","description":"可选 1920x1080 / 1280x960 / 1024x1024"}},"required":["提示词"]}
""";
    private const string SchemaSpeak = """
{"type":"object","properties":{"文本":{"type":"string","description":"要念出来的文字；口语化，别塞代码块、表格或长链接"},"音色":{"type":"string","description":"可选：stella（女声）/ tide（男声）；留空用设置里的"}},"required":["文本"]}
""";
    private const string SchemaListen = """
{"type":"object","properties":{"音频路径":{"type":"string","description":"本地音频文件绝对路径（wav / ogg / mp3，≤8MB、≤120 秒）"}},"required":["音频路径"]}
""";
    private const string SchemaVision = """
{"type":"object","properties":{"图片路径":{"type":"string","description":"本地图片绝对路径"},"问题":{"type":"string","description":"可选，要问的问题"}},"required":["图片路径"]}
""";
    private const string SchemaBlender = """
{"type":"object","properties":{"代码":{"type":"string","description":"Blender Python(bpy) 脚本"},"输出":{"type":"string","description":"可选，.blend / .glb / .obj 路径"},"工作目录":{"type":"string"}},"required":["代码"]}
""";
    private const string SchemaGitHub = """
{"type":"object","properties":{"操作":{"type":"string","enum":["me","repos","issues","issue","search","create_issue"]},"仓库":{"type":"string","description":"owner/name"},"编号":{"type":"integer"},"查询":{"type":"string"},"标题":{"type":"string"},"内容":{"type":"string"}},"required":["操作"]}
""";
    private const string SchemaRemember = """
{"type":"object","properties":{"内容":{"type":"string","description":"要长期记住的事实或用户偏好"}},"required":["内容"]}
""";
    private const string SchemaForget = """
{"type":"object","properties":{"序号":{"type":"integer","description":"长期记忆里的序号"}},"required":["序号"]}
""";
    private const string SchemaInstallExt = """
{"type":"object","properties":{"路径":{"type":"string","description":".dslt / .dslp 文件绝对路径"}},"required":["路径"]}
""";
    private const string SchemaMakeExt = """
{"type":"object","properties":{"类型":{"type":"string","enum":["tool","skin"]},"目录":{"type":"string","description":"放清单和文件的绝对路径"},"输出":{"type":"string","description":"要生成的扩展包绝对路径"}},"required":["目录","输出"]}
""";
    private const string SchemaComputer = """
{"type":"object","properties":{"动作":{"type":"string","enum":["截图","移动","点击","双击","右键","输入","按键","滚动","等待"]},"x":{"type":"number"},"y":{"type":"number"},"relative":{"type":"boolean","description":"true 时 x/y 是 0~1 的相对坐标"},"text":{"type":"string"},"key":{"type":"string","description":"如 enter / ctrl+c"},"amount":{"type":"integer"}},"required":["动作"]}
""";
    private const string SchemaSplit = """
{"type":"object","properties":{"tasks":{"type":"array","description":"2~5 个互相独立的子任务","items":{"type":"object","properties":{"role":{"type":"string","description":"角色名"},"task":{"type":"string","description":"自包含的具体任务"}},"required":["role","task"]}}},"required":["tasks"]}
""";
    private const string SchemaKnowledge = """
{"type":"object","properties":{"主题":{"type":"string","description":"要查的主题或问题"}},"required":["主题"]}
""";
    private const string SchemaTodo = """
{"type":"object","properties":{"任务":{"type":"array","description":"完整清单，整份覆盖旧的（不要只发改动的那一条）","items":{"type":"object","properties":{"内容":{"type":"string","description":"一步要做的事，动词开头、一句话"},"状态":{"type":"string","enum":["待办","进行中","已完成"]}},"required":["内容","状态"]}},"序号":{"type":"integer","description":"只想改一条时用：第几项，从 1 开始"},"状态":{"type":"string","enum":["待办","进行中","已完成"],"description":"配合「序号」改一条的状态"}}}
""";
    private const string SchemaFreeInput = """
{"type":"object","properties":{"输入":{"type":"string","description":"交给这个工具处理的输入内容"}},"required":["输入"]}
""";
    private const string SchemaCheckpoint = """
{"type":"object","properties":{"操作":{"type":"string","enum":["列表","回退","清理"],"description":"默认列表：看这个会话有哪些检查点；回退：把某个文件还原到指定检查点（不填序号=最近一格）；清理：删掉本会话全部检查点"},"序号":{"type":"integer","description":"回退到第几格（列表里 # 后面的数字）"}}}
""";

    private const string SchemaWenxin = """
{"type":"object","properties":{"问题":{"type":"string","description":"要问文心助手的完整问题；它看不到我们的对话，所以要把背景一起写进去"}},"required":["问题"]}
""";

    private const string SchemaLocalAi = """
{"type":"object","properties":{"程序":{"type":"string","description":"用哪个本机程序（填配置里的名字，如『豆包 CLI』『Claude Code』）；留空用第一个启用的"},"问题":{"type":"string","description":"要问这个本机程序的完整问题；它看不到我们的对话，所以要把背景、要求一起写清楚"},"工作目录":{"type":"string","description":"可选：在哪个目录里运行（如某个项目路径）；不填用配置里的默认值"}},"required":["问题"]}
""";

    /// <summary>这次决策要不要发原生工具（接口支持、且这条线路没拒过）。</summary>
    private bool NativeToolsWanted()
    {
        if (Backend == "local" || Backend == "llm") return false;
        if (!_api.Configured) return false;
        return _api.NativeToolsAllowed;
    }

    /// <summary>把当前可用的工具编成原生定义（ASCII 短名 + JSON Schema）。</summary>
    private List<ApiTool> BuildNativeTools()
    {
        var list = new List<ApiTool>();
        void Add(string native, string tool, string desc, string schema)
        {
            if (!ToolAllowedInMode(tool)) return;
            if (FastMode && tool == ToolKnowledge) return;
            if (tool == ToolBlender && BlenderRunner == null) return;
            if (tool == ToolGitHub && GitHubRunner == null) return;
            if (tool == ToolSplit && SplitRunner == null) return;
            if (!WebSearchEnabled && tool is ToolSearch or ToolResearch) return;
            list.Add(new ApiTool { Name = native, Description = desc, ParametersJson = schema });
        }

        // 工具描述发给模型看，跟着 Language 走。中文侧不改，英文侧只换描述、不换工具名和参数名。
        string D(string zh, string en) => En ? en : zh;

        Add("run_command", ToolRunCommand,
            D("在用户电脑上执行一条 " + Platform.ShellName + " 命令并返回输出（最长 10 分钟）。系统操作、安装、跑工具时用。",
              "Run a " + Platform.ShellName + " command on the user's machine and return its output (max 10 min). Use for system tasks, installs, CLI tools."),
            SchemaRunCommand);
        Add("run_python", ToolPython,
            D("运行一段 Python 3 脚本并返回输出与报错。批量处理、解析、转换、计算、抓取等杂活用它最省事。",
              "Run a Python 3 script and return output plus traceback. The most convenient way to do batch work, parsing, conversion, math or scraping."),
            SchemaRunPython);
        Add("write_file", ToolWriteFile,
            D("写入或覆盖一个文本文件（必须用绝对路径）。长文件请分段写入或改用 Python 脚本生成。",
              "Write or overwrite a text file (absolute path required). For long files, write in parts or generate them with a Python script."),
            SchemaWriteFile);
        Add("read_file", ToolReadFile,
            D("读取文本文件内容（绝对路径）。", "Read a text file (absolute path)."), SchemaReadFile);
        Add("open_file", ToolOpenFile,
            D("用系统默认程序打开本地文件；可执行文件/脚本也能打开（等于运行它），别反复调用。",
              "Open a local file with the system default app. Executables and scripts will run — do not call repeatedly."),
            SchemaOpenFile);
        Add("web_search", ToolSearch,
            D("联网搜索，返回标题/链接/摘要。查价格、查资料、找最新信息时优先用；它已内置爬虫，不要用 curl 代替。",
              "Search the web; returns titles, links and snippets. Use it for anything current — it has a built-in crawler, never substitute curl."),
            SchemaSearch);
        Add("deep_research", ToolResearch,
            D("多轮子查询 + 抓多篇网页正文 + 汇总成带来源的 Markdown 研究报告（自动存盘）。用户说「调研 / 全面了解 / 整理报告」时用，耗时较长。",
              "Multi-round search + several full-page reads → a sourced Markdown report saved to disk. Use when the user asks for research or a report; it takes a while."),
            SchemaResearch);
        Add("fetch_url", ToolFetch,
            D("抓取指定网页并提取正文（自动去标签、限长）。",
              "Fetch a page and extract its main text (tags stripped, length capped)."), SchemaFetch);
        Add("render_page", ToolRender,
            D("用本机浏览器无头把网页或一段 HTML 渲染成 PNG，返回图片路径。页面靠 JS 画出来（图表/Canvas/SPA）时用。",
              "Render a URL or HTML snippet to PNG with the local headless browser; returns the image path. Use when the page is drawn by JS (charts, canvas, SPA)."),
            SchemaRender);
        Add("generate_image", ToolImage,
            D("调用文生图模型生成图片并保存到本地，返回路径。用户要画图/配图/图标/海报时用。",
              "Generate an image from a text prompt, save it locally and return the path. Use whenever visuals are needed."),
            SchemaImage);
        Add("design", ToolDesign,
            D("产出设计稿：把完整 HTML（含内联 CSS）存成版本化文件，按预设尺寸渲染成 PNG 预览，并登记到「设计稿」面板。做页面/UI/海报/封面时用它，而不是只把 HTML 贴在回复里。同名会递增版本，便于迭代对比。",
              "Produce a design: save full HTML (inline CSS) as a versioned file, render a PNG preview at a preset size, and register it in the design panel. Use for pages/UI/posters/covers instead of pasting HTML into the reply. Same name bumps the version for iteration."),
            SchemaDesign);
        Add("workflow", ToolWorkflow,
            D("往视频工作流画布上摆节点并连线：脚本（提示词）/ 图片（首帧）/ 视频（生成镜头）/ 成片（汇总导出）。坐标不给就按依赖自动排版。用户说「搭个分镜 / 布置工作流 / 把这段脚本拆成几个镜头」时用；只搭结构，不自动生成（生成由用户点「生成片段」或再调一次 操作=运行）。",
              "Lay out nodes and edges on the video-workflow canvas: script (prompt) / image (first frame) / video (generate a shot) / output (collect & export). Missing coordinates are auto-laid-out by dependency. Use when the user asks to build a storyboard or workflow; it only builds the graph, it does not spend credits until run."),
            SchemaWorkflow);
        Add("generate_video", ToolVideo,
            D("调用文生视频模型生成一段短视频（异步，通常 30~120 秒），保存到本地并返回路径。",
              "Generate a short video from a text prompt (async, usually 30-120 s), save it locally and return the path."),
            SchemaVideo);
        Add("speak", ToolSpeak,
            D("把一段文字合成为语音并保存成本地音频，返回路径（用户要听、要配音、要做旁白时用）。" +
              "只用口语化的正文，别把代码块、表格、链接塞进来 —— 那些念出来是噪音。",
              "Synthesize text into a local audio file and return its path. Use for narration or when the user wants to hear something. " +
              "Only pass speakable prose, never code blocks, tables or URLs."),
            SchemaSpeak);
        Add("listen_audio", ToolListen,
            D("把本地录音转成文字（语音识别）。用户给了一段录音、或需要听写会议记录时用。",
              "Transcribe a local audio file to text. Use when the user hands you a recording or asks for a transcript."),
            SchemaListen);
        Add("view_image", ToolVision,
            D("看本地图片：把图片以 base64 附进模型请求，用当前模型识别内容/读文字/检查截图。",
              "Look at a local image: attaches it inline as base64 to the current model to describe it, read text, or check a screenshot."),
            SchemaVision);
        Add("blender", ToolBlender,
            D("后台运行 Blender Python(bpy) 脚本，做 3D 建模/场景/渲染、导出 GLB/OBJ。",
              "Run Blender Python (bpy) scripts headlessly for 3D modeling, scenes, rendering and GLB/OBJ export."),
            SchemaBlender);
        Add("github", ToolGitHub,
            D("代表用户操作他的 GitHub：读仓库、看 issue、搜索、建 issue。",
              "Act on the user's GitHub account: read repos, list issues, search, create issues."),
            SchemaGitHub);
        Add("remember", ToolRemember,
            D("把重要事实或用户偏好写进长期记忆（跨会话有效）。",
              "Save an important fact or user preference to long-term memory (persists across sessions)."),
            SchemaRemember);
        Add("forget", ToolForget,
            D("删除长期记忆里指定序号的一条。", "Delete one long-term memory entry by its index."),
            SchemaForget);
        Add("install_extension", ToolInstallExt,
            D("把用户下载的 .dslt / .dslp 扩展包装进 deepsleep。",
              "Install a downloaded .dslt / .dslp extension package into deepsleep."),
            SchemaInstallExt);
        Add("pack_extension", ToolMakeExt,
            D("把目录打成可分发的 .dslt 工具包或 .dslp 皮肤包。",
              "Package a directory into a distributable .dslt tool or .dslp skin."),
            SchemaMakeExt);
        Add("computer_use", ToolComputer,
            D("操作本机鼠标键盘（截图/点击/输入/按键/滚动），执行后自动截图并读屏，返回界面描述与可点坐标。",
              "Drive the real mouse and keyboard (screenshot/click/type/keys/scroll), then screenshot and read the screen back with clickable coordinates."),
            SchemaComputer);
        Add("split_task", ToolSplit,
            D("把一个复杂任务拆成 2~5 个互相独立的子任务，交给独立子智能体并行执行，最后汇总。",
              "Split a complex task into 2-5 independent sub-tasks run in parallel by separate sub-agents, then merge their output."),
            SchemaSplit);
        Add("knowledge_search", ToolKnowledge,
            D("查 deepsleep 自身的知识库（软件规格、用法、扩展格式）。",
              "Query deepsleep's own knowledge base (product spec, usage, extension format)."),
            SchemaKnowledge);
        Add("todo_write", ToolTodo,
            D("维护多步任务的清单：开工前先把步骤列出来，每做完一步立刻更新状态。用户会在对话上方实时看到进度，" +
              "你自己也会在每轮开头收到当前清单，长任务不会做到一半忘记还剩什么。",
              "Maintain the checklist for multi-step work: list the steps before starting, then update status after each one. " +
              "The user sees live progress, and the current list is fed back to you every turn so long tasks never lose track."),
            SchemaTodo);
        Add("checkpoint", ToolCheckpoint,
            D("文件检查点：看「写入文件」留下的历史快照，或把某个文件退回到其中一格。写坏了、改错版本、想撤回一次覆盖时用它。" +
              "每次覆盖/新建文件之前系统都会自动留一格，你不用手动存。",
              "File checkpoints: list the snapshots taken before each write, or restore a file to one of them. " +
              "A snapshot is taken automatically before every write, so you never have to save manually."),
            SchemaCheckpoint);
        Add("wenxin", ToolWenxin,
            D("问百度文心助手（网页版）。它在你电脑后台的一个浏览器里运行：不需要 API Key、也不花额度，适合查百科式知识、" +
              "要一段成稿、或者让百度那边出一张图。它看不到我们这边的对话，所以要把背景和问题一起写清楚。" +
              "偶尔会撞上「百度安全验证」，那时要让用户点界面上的「打开浏览器处理」手动过一次。",
              "Ask Baidu's Wenxin assistant through a background browser on this machine. No API key, no token cost. " +
              "It cannot see our conversation, so include the full context in the question."),
            SchemaWenxin);
        Add("local_ai", ToolLocalAi,
            D("调用你电脑上装的本机 AI 程序（豆包 CLI / Claude Code / Codex / 自己写的脚本）在背后答一次话。" +
              "适合用它自己的模型/额度/插件做二次处理，或让它读本机项目。它看不到我们的对话，要把背景写清楚。" +
              "要先用设置 → 本机 AI 把程序加进来。",
              "Call an AI program installed on this machine (Doubao CLI / Claude Code / Codex / your own script) " +
              "to answer once in the background. It cannot see our conversation, so include full context. " +
              "Add the program first in Settings → Local AI."),
            SchemaLocalAi);

        // 用户装的 .dslt 自定义工具：名字转成 ASCII，装不上也没关系（中文名在 GPT/Gemini 上会被拒）
        foreach (var t in _customTools)
        {
            if (!ToolAllowedInMode(t.Name)) continue;
            list.Add(new ApiTool
            {
                Name = CustomNativeName(t.Id),
                Description = string.IsNullOrWhiteSpace(t.PromptLine) ? "用户安装的自定义工具：" + t.Name : t.PromptLine,
                ParametersJson = SchemaFreeInput,
            });
        }
        return list;
    }

    /// <summary>
    /// 能不能并发跑：只读、不写盘、不改会话可见状态。
    /// 判断标准是「两个同批执行时，顺序对用户有没有意义」——读文件、抓网页、搜索、
    /// 查知识库这几种先后无所谓；写文件、跑命令、生成图片视频、操作电脑必须保序，一律串行。
    /// </summary>
    private static bool ParallelTool(string name) =>
        name is ToolReadFile or ToolFetch or ToolSearch or ToolKnowledge;

    /// <summary>自定义工具的原生名：custom_&lt;id&gt;，只留 ASCII 安全字符。</summary>
    private static string CustomNativeName(string id)
    {
        var sb = new StringBuilder("custom_");
        foreach (char c in (id ?? ""))
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.ToString();
    }

    /// <summary>原生名 → 内部工具名（自定义工具按 id 找回原名，其余走别名表）。</summary>
    private string ResolveNativeName(string native)
    {
        if (native.StartsWith("custom_", StringComparison.OrdinalIgnoreCase))
        {
            var t = _customTools.FirstOrDefault(x =>
                string.Equals(CustomNativeName(x.Id), native, StringComparison.OrdinalIgnoreCase));
            if (t != null) return t.Name;
        }
        return NormalizeToolName(native);
    }

    /// <summary>arguments 字符串 → JsonElement（半截 JSON 交空对象，让工具回一句参数错误让模型重试）。</summary>
    private static JsonElement ParseToolArgs(string? json)
    {
        try
        {
            using var d = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return d.RootElement.Clone();
        }
        catch
        {
            using var d = JsonDocument.Parse("{}");
            return d.RootElement.Clone();
        }
    }

    /// <summary>收齐这一轮的调用：原生优先；没有原生调用才去解析文本 JSON（含一次多条的写法）。</summary>
    private List<ToolCall> CollectToolCalls(string? reply, bool useDecision, List<ApiToolCall> nativeCalls)
    {
        var list = new List<ToolCall>();
        if (!useDecision) return list;
        if (nativeCalls.Count > 0)
        {
            foreach (var c in nativeCalls)
            {
                string name = ResolveNativeName(c.Name);
                if (string.IsNullOrWhiteSpace(name)) continue;
                list.Add(new ToolCall(name, ParseToolArgs(c.Arguments), c.Id, c.Name, true));
            }
            return list;
        }
        foreach (var (name, args) in ParseTextToolCalls(reply))
            list.Add(new ToolCall(NormalizeToolName(name), args, "", "", false));
        return list;
    }

    /// <summary>文本协议兜底：支持单个 {"tool_call":…}，也支持一次多条的 {"tool_calls":[…]} / 连写多个 JSON。</summary>
    private List<(string Name, JsonElement Args)> ParseTextToolCalls(string? reply)
    {
        var list = new List<(string Name, JsonElement Args)>();
        string text = (reply ?? "").Trim();
        if (text.Length == 0) return list;

        if (TryParseToolCallArray(text, out var many))
        {
            list.AddRange(many);
            return list;
        }

        if (!TryParseToolCall(text, out string first, out JsonElement firstArgs)) return list;
        list.Add((first, firstArgs));

        // 同一轮里还连写了别的调用：只在「整段就是 JSON」时才往下扫，
        // 否则模型在正文里举例写的 {"name":"write_file",...} 也会被当成真调用执行。
        if (!text.TrimStart().StartsWith('{')) return list;
        int idx = text.IndexOf('{');
        while (idx >= 0)
        {
            int end = FindJsonEnd(text, idx);
            if (end > idx && TryParseToolObject(text[idx..end], out string nm, out JsonElement ar) &&
                IsKnownToolName(nm) && !list.Any(x => x.Name == nm && x.Args.GetRawText() == ar.GetRawText()))
                list.Add((nm, ar));
            idx = text.IndexOf('{', idx + 1);
        }
        return list;
    }

    /// <summary>名字认不认识（内置中文名 / 别名 / 自定义工具）。认不出来就别当工具调用，免得把普通 JSON 也执行了。</summary>
    private bool IsKnownToolName(string name)
    {
        string n = (name ?? "").Trim();
        if (n.Length == 0) return false;
        if (ToolNames.Contains(n)) return true;
        if (NormalizeToolName(n) != n) return true;
        return _customTools.Any(t => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(t.Id, n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>{"tool_calls":[{…},{…}]} 形态：找包含它的对象，逐个解析成工具调用。</summary>
    private static bool TryParseToolCallArray(string reply, out List<(string Name, JsonElement Args)> calls)
    {
        calls = new List<(string, JsonElement)>();
        int marker = reply.IndexOf("tool_calls", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return false;
        int start = reply.LastIndexOf('{', marker);
        while (start >= 0)
        {
            int end = FindJsonEnd(reply, start);
            if (end > start)
            {
                try
                {
                    using var doc = JsonDocument.Parse(reply[start..end]);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("tool_calls", out var arr) &&
                        arr.ValueKind == JsonValueKind.Array)
                    {
                        var got = new List<(string, JsonElement)>();
                        foreach (var e in arr.EnumerateArray())
                            if (e.ValueKind == JsonValueKind.Object &&
                                TryParseToolObject(e.GetRawText(), out string nm, out JsonElement ar) &&
                                !string.IsNullOrWhiteSpace(nm))
                                got.Add((nm, ar));
                        if (got.Count > 0)
                        {
                            calls = got;
                            return true;
                        }
                    }
                }
                catch { /* 不是这一段，往上继续找 */ }
            }
            start = start > 0 ? reply.LastIndexOf('{', start - 1) : -1;
        }
        return false;
    }

    /// <summary>「拆分任务」的执行器（由内核注入）：参数是工具调用的原始 JSON，返回汇总结论文本。</summary>
    public Func<string, CancellationToken, Task<string>>? SplitRunner;

    /// <summary>判断这段输出「像是要调工具」但没能解析成功。</summary>
    private static bool LooksLikeToolAttempt(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return false;
        string r = reply;

        if (r.Contains("\"tool\"", StringComparison.Ordinal)) return true;
        if (r.Contains("tool_call", StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Contains("function_call", StringComparison.OrdinalIgnoreCase)) return true;
        if (r.Contains("invoke name=\"", StringComparison.Ordinal)) return true;
        if (r.Contains("DSML", StringComparison.Ordinal)) return true;
        if (r.Contains("<|tool", StringComparison.Ordinal)) return true;   // OpenAI 原生 function calling 标记

        // 裸的 {"name":"write_to_file","arguments":{…}}：有参数键 + 认识的工具名（含英文别名）
        bool hasArgsKey = r.Contains("\"arguments\"", StringComparison.OrdinalIgnoreCase) ||
                          r.Contains("\"args\"", StringComparison.OrdinalIgnoreCase) ||
                          r.Contains("\"parameters\"", StringComparison.OrdinalIgnoreCase);
        if (!hasArgsKey) return false;

        foreach (Match m in Regex.Matches(r, "\"name\"\\s*:\\s*\"([^\"]+)\""))
        {
            string raw = m.Groups[1].Value.Trim();
            if (ToolNames.Contains(raw)) return true;            // 本来就是我们定义的名字
            if (NormalizeToolName(raw) != raw) return true;      // 命中英文/中文别名表
        }
        return false;
    }

    /// <summary>把模型可能输出的工具别名归一成正式工具名。</summary>
    internal static string NormalizeToolName(string tool)
    {
        string t = (tool ?? "").Trim();
        if (t.Length == 0) return t;

        // 先按「驼峰拆词 + 分隔符统一成下划线 + 全小写」做一次宽松匹配，
        // 兼容 writeToFile / write-to-file / Write To File / WRITE_FILE 各种写法
        string key = Regex.Replace(t, "([a-z0-9])([A-Z])", "$1_$2");
        key = Regex.Replace(key.ToLowerInvariant().Replace('-', '_').Replace(' ', '_'), @"_+", "_").Trim('_');

        string? mapped = key switch
        {
            // 写入文件
            "write_to_file" or "write_file" or "writefile" or "write" or "save_file" or "savefile"
                or "save" or "create_file" or "createfile" or "file_write" or "filewrite"
                or "output_file" or "写入" or "写文件" or "保存文件" or "创建文件" => ToolWriteFile,

            // 读取文件
            "read_file" or "readfile" or "read" or "open_and_read" or "cat" or "view_file"
                or "读取" or "读文件" or "查看文件" => ToolReadFile,

            // 打开文件（交给系统默认程序）
            "open_file" or "openfile" or "open" or "launch_file" or "打开" or "打开文件" => ToolOpenFile,

            // 运行命令
            "run_command" or "runcommand" or "run_cmd" or "execute_command" or "exec_command"
                or "shell" or "bash" or "cmd" or "terminal" or "run_shell" or "execute"
                or "运行" or "执行命令" or "命令行" => ToolRunCommand,

            // 运行 Python
            "run_python" or "runpython" or "python" or "execute_python" or "python_script"
                or "run_script" or "运行python" or "执行python" => ToolPython,

            // 搜索 / 研究
            "web_search" or "websearch" or "search" or "search_web" or "google" or "联网搜索"
                or "网络搜索" or "网页搜索" or "在线搜索" or "搜索" => ToolSearch,
            "deep_research" or "deepresearch" or "research" or "deep_dive" or "深度研究"
                or "深度调研" or "深入研究" or "研究报告" or "调研报告" => ToolResearch,

            // 抓网页
            "fetch_url" or "fetch" or "crawl" or "http_get" or "get_url" or "scrape"
                or "web_fetch" or "抓取网页" or "抓网页" or "读取网页" => ToolFetch,
            "screenshot" or "render" or "render_page" or "page_screenshot" or "html2png"
                or "渲染图片" or "渲染网页" or "网页截图" or "截图" => ToolRender,
            "design" or "design_draft" or "make_design" or "create_design" or "design_page"
                or "设计稿" or "出稿" or "做设计" or "设计页面" => ToolDesign,
            "workflow" or "build_workflow" or "storyboard" or "video_workflow" or "layout_nodes"
                or "布置节点" or "工作流" or "分镜" or "分镜拆解" or "搭分镜" or "画布节点" => ToolWorkflow,

            // 图片
            "generate_image" or "gen_image" or "text_to_image" or "image_gen" or "draw_image"
                or "create_image" or "image" or "生成图片" or "画图" or "作图" => ToolImage,
            "computer" or "computer_use" or "mouse" or "keyboard" or "操作电脑" or "控制鼠标" or "控制电脑" => ToolComputer,
            "install_ext" or "install_extension" or "安装扩展" or "装扩展" => ToolInstallExt,
            "make_ext" or "pack_ext" or "pack_extension" or "build_skin" or "制作扩展" or "打包扩展" or "做皮肤" => ToolMakeExt,
            "generate_video" or "gen_video" or "text_to_video" or "video_gen" or "create_video"
                or "make_video" or "video" or "生成视频" or "做视频" or "生成动画" => ToolVideo,
            "see_image" or "view_image" or "image_to_text" or "vision" or "ocr" or "describe_image"
                or "看图" or "识别图片" or "图片理解" => ToolVision,

            // Blender 建模
            "blender" or "blender_modeling" or "blender_model" or "model_3d" or "3d_model" or "bpy"
                or "blender建模" or "建模" or "3d建模" => ToolBlender,

            // GitHub 连接器
            "github" or "github_api" or "gh" or "github操作" => ToolGitHub,

            // 记忆
            "remember" or "memory_save" or "save_memory" or "memorize" or "记住" or "记下来" => ToolRemember,
            "forget" or "memory_delete" or "delete_memory" or "删除记忆" or "忘记" => ToolForget,

            // 拆分任务 / 子智能体
            "split_task" or "split_tasks" or "splittask" or "split" or "delegate" or "sub_agents" or "subagents"
                or "spawn_agents" or "parallel_tasks" or "orchestrate" or "dispatch"
                or "拆分任务" or "拆分" or "并行" or "子智能体" or "并行处理" => ToolSplit,

            // 知识库
            "knowledge" or "knowledge_search" or "search_knowledge" or "kb_search" or "kb"
                or "查知识库" or "知识库" => ToolKnowledge,

            // 任务清单
            "todo" or "todos" or "todo_write" or "todowrite" or "write_todo" or "write_todos" or "update_todos"
                or "task_list" or "tasklist" or "checklist" or "plan_steps"
                or "任务清单" or "待办" or "计划" or "进度" => ToolTodo,

            // 检查点 / 回退
            "checkpoint" or "checkpoints" or "snapshot" or "restore_file" or "rewind" or "rollback"
                or "undo" or "revert" or "检查点" or "快照" or "回退" or "撤回" or "撤销" or "恢复文件" => ToolCheckpoint,

            // 文心助手（后台浏览器，不用 Key）
            "wenxin" or "wenxin_assistant" or "baidu" or "ernie" or "yiyan"
                or "文心" or "文心一言" or "文心助手" or "百度文心" => ToolWenxin,

            // 本机 AI 程序（背后代理）
            "local_ai" or "localai" or "local_agent" or "cli_agent" or "doubao_cli" or "claude_code"
                or "本机 AI" or "本机AI" or "本机助手" or "豆包 CLI" or "豆包" => ToolLocalAi,

            _ => null,
        };
        if (mapped != null) return mapped;

        // 没命中别名表：原样返回，让工具层报「未知工具」，模型据此修正
        return t;
    }

    /// <summary>工具能力的单一分类源；应用内部记忆与会话持久化不算模型文件操作。 ///</summary>
    public static IReadOnlyList<string> ToolCapabilities(string tool, JsonElement args = default)
    {
        tool = NormalizeToolName(tool);
        return tool switch
        {
            ToolReadFile or ToolVision => new[] { CapabilityRead },
            ToolWriteFile or ToolImage or ToolVideo or ToolDesign or ToolWorkflow => new[] { CapabilityWrite },
            ToolOpenFile => Sandbox.IsExecutableLike(GetArg(args, "路径") ?? "")
                ? new[] { CapabilityOpen, CapabilityRead, CapabilityWrite, CapabilityCommand }
                : new[] { CapabilityOpen },
            ToolInstallExt or ToolMakeExt => new[] { CapabilityRead, CapabilityWrite },
            ToolComputer => new[] { CapabilityRead, CapabilityWrite, CapabilityCommand, CapabilityComputer },
            ToolRunCommand or ToolPython or ToolBlender => new[] { CapabilityRead, CapabilityWrite, CapabilityCommand },
            ToolSearch or ToolResearch or ToolFetch or ToolRender or ToolGitHub or ToolRemember or ToolForget
                or ToolKnowledge or ToolTodo or ToolWenxin or ToolLocalAi => Array.Empty<string>(),
            // 子智能体是按 boom 权限跑的（它们没人给确认），所以拆任务等于要动手：
            // chat 模式禁、plan 模式也禁，别让它成为绕过模式限制的后门。
            ToolSplit => new[] { CapabilityWrite, CapabilityCommand },
            // 检查点：只看清单不需要授权；回退 / 清理会动文件，按写操作走确认
            ToolCheckpoint => IsCheckpointWrite(args) ? new[] { CapabilityWrite } : Array.Empty<string>(),
            // 自定义工具是本机脚本，未知工具也不能作为安全能力放行。
            _ => new[] { CapabilityRead, CapabilityWrite, CapabilityCommand },
        };
    }

    /// <summary>检查点这次是不是要动文件（回退 / 清理）；只列清单不算写。</summary>
    private static bool IsCheckpointWrite(JsonElement args)
    {
        string op = GetArg(args, "操作") ?? GetArg(args, "action") ?? "";
        if (string.IsNullOrEmpty(op)) return false;
        return op.Contains('清') || op.Contains("回退") || op.Contains("恢复") ||
               op.Contains("撤回") || op.Contains("撤销");
    }

    /// <summary>
    /// 当前运行模式允不允许这个工具。
    /// chat = 只有不碰本机的（搜索/记忆/知识库）；plan = 再加只读（读文件、抓网页、看图），
    /// 但一个字节都不许写 —— 这就是「先规划、后执行」的硬闸门，不是靠模型自觉；
    /// work / boom 全放行（work 另外还要过逐次确认）。
    /// </summary>
    private bool ToolAllowedInMode(string tool, JsonElement args = default)
    {
        if (RunMode == "chat") return ToolCapabilities(tool, args).Count == 0;
        if (RunMode == "plan")
        {
            var caps = ToolCapabilities(tool, args);
            foreach (string c in caps)
                if (c != CapabilityRead) return false;
            return true;
        }
        return true;
    }

    public async Task<bool> AuthorizeCapabilityAsync(int sid, string capability, string detail, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (RunMode == "chat") return false;
        if (RunMode == "boom") return true;
        bool approved;
        if (CapabilityConfirmRequested != null)
            approved = await CapabilityConfirmRequested(sid, capability, detail, ct).WaitAsync(ct);
        else if (ConfirmRequested != null)
            approved = await ConfirmRequested(sid, $"[capability:{capability}]\n{detail}").WaitAsync(ct);
        else
            return false;
        ct.ThrowIfCancellationRequested();
        return approved && RunMode != "chat";
    }

    /// <summary>用户这句话是否在要「深度研究 / 调研 / 整份资料」。</summary>
    private static bool WantsResearch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return Regex.IsMatch(text, @"研究|调研|深度了解|全面了解|资料汇总|整理一份|帮我查查|查一查");
    }

    /// <summary>用户这句话是否在要搜索 / 查资料 / 做研究（chat 模式下据此启用工具通道）。</summary>
    private static bool WantsSearchOrResearch(string? text)
        => !string.IsNullOrWhiteSpace(text) && (IsSearchIntent(text!) || WantsResearch(text));

    /// <summary>搜索一次：优先爬虫脚本，失败回退内核内置爬虫；都没结果返回 null。</summary>
    private async Task<List<SearchHit>?> SearchOnceAsync(string query, CancellationToken ct)
    {
        if (RunMode == "boom")
        {
            var viaScript = await SearchViaScriptAsync(query, ct);
            if (viaScript is { Count: > 0 }) return viaScript;
        }
        var (_, hits) = await WebCrawler.SearchAsync(query, ct);
        return hits.Count > 0 ? hits : null;
    }

    // 工具实现

    /// <summary>工具执行入口。外面这层只管两件事：把工具名归一化，再往运行轨迹里记一行
    /// （名字、参数摘要、耗时、成败、结果大小）。真正的分发在 ExecuteToolCoreAsync。</summary>
    private async Task<string> ExecuteToolAsync(string tool, JsonElement args, int sid,
                                                 CancellationToken ct)
    {
        string name = NormalizeToolName(tool);
        var sw = Stopwatch.StartNew();
        string result;
        try
        {
            result = await ExecuteToolCoreAsync(name, args, sid, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            Traces?.Write(sid, _traceTurn, "tool", name, ArgSummary(args), sw.ElapsedMilliseconds, false, 0, ex.Message);
            throw;
        }
        sw.Stop();
        string full = _lastToolFull ?? result ?? "";
        bool ok = !LooksLikeToolFailure(result);
        Traces?.Write(sid, _traceTurn, "tool", name, ArgSummary(args), sw.ElapsedMilliseconds,
                      ok, full.Length, ok ? "" : ClipText(result, 160));
        // 工具没产出内容时返回空串而不是 null：调用方会把它塞进 tool_result 回灌给模型，
        // null 会被序列化成字面量 null，模型看到的就是「工具返回 null」，容易误解成调用失败。
        return result ?? "";
    }

    /// <summary>参数摘要：只留能看懂「这一步干了什么」的部分，「内容 / 代码 / HTML」这类大块字段不进轨迹。</summary>
    private static string ArgSummary(JsonElement args)
    {
        try
        {
            if (args.ValueKind != JsonValueKind.Object) return ClipText(args.GetRawText(), 200);
            var parts = new List<string>();
            foreach (var p in args.EnumerateObject())
            {
                if (p.Name is "内容" or "代码" or "HTML" or "html" or "content" or "code") continue;
                string v = p.Value.ValueKind == JsonValueKind.String
                    ? p.Value.GetString() ?? ""
                    : p.Value.GetRawText();
                parts.Add(p.Name + "=" + ClipText(v, 80));
                if (parts.Count >= 5) break;
            }
            return string.Join(" · ", parts);
        }
        catch { return ""; }
    }

    private static string ClipText(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>结果文本看起来是失败（工具自己报错，不是异常）。轨迹用它标 ok=false。</summary>
    private static bool LooksLikeToolFailure(string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return false;
        string r = result!;
        if (r.StartsWith("参数错误", StringComparison.Ordinal) ||
            r.StartsWith("沙箱拦截", StringComparison.Ordinal) ||
            r.StartsWith("未知工具", StringComparison.Ordinal) ||
            r.StartsWith("未获得", StringComparison.Ordinal) ||
            r.StartsWith("文件不存在", StringComparison.Ordinal) ||
            r.StartsWith("打开文件失败", StringComparison.Ordinal) ||
            r.Contains("执行失败：", StringComparison.Ordinal) ||
            r.Contains("未获得「", StringComparison.Ordinal)) return true;
        return false;
    }

    private async Task<string> ExecuteToolCoreAsync(string tool, JsonElement args, int sid,
                                                 CancellationToken ct)
    {
        tool = NormalizeToolName(tool);
        _lastToolFull = null;   // 每次工具调用重新记，免得上一个工具的输出串到下一张卡片
        _lastImagePath = null;
        _lastVideoPath = null;
        if (!ToolAllowedInMode(tool, args))
            return RunMode == "plan"
                ? $"当前是「规划」模式：只允许看（读文件 / 搜索 / 抓网页 / 查知识库 / 看图），不允许「{tool}」这类会改动本机或外发的操作。先把方案讲清楚、和用户对齐，再切到 work / boom 执行。"
                : $"chat 模式不允许工具「{tool}」涉及的本地文件操作或命令执行。";
        foreach (string capability in ToolCapabilities(tool, args))
            if (!await AuthorizeCapabilityAsync(sid, capability, $"工具：{tool}\n参数：{args}", ct))
                return $"未获得「{capability}」授权，已取消工具「{tool}」。";
        ct.ThrowIfCancellationRequested();
        if (!ToolAllowedInMode(tool, args)) return "模式已切换，操作已取消。";
        try
        {
            return tool switch
            {
                ToolRunCommand => await RunCommandTool(args, sid, ct),
                ToolPython => await PythonTool(args, sid, ct),
                ToolImage => await ImageTool(args, sid, ct),
                ToolSpeak => await SpeakTool(args, ct),
                ToolListen => await ListenTool(args, ct),
                ToolVideo => await VideoTool(args, sid, ct),
                ToolBlender => BlenderRunner == null
                    ? "Blender 连接器没启用：让用户去设置 →  连接器 点「连接」Blender（会自动找安装路径）。"
                    : await BlenderRunner(GetArg(args, "操作") ?? "", args.GetRawText(), ct),
                ToolGitHub => GitHubRunner == null
                    ? "GitHub 连接器没启用：让用户去设置 →  连接器 里连上账号。"
                    : await GitHubRunner(GetArg(args, "操作") ?? "", args.GetRawText(), ct),
                ToolInstallExt => InstallExtTool(args),
                ToolMakeExt => MakeExtTool(args),
                ToolComputer => await ComputerTool(args, sid, ct),
                ToolKnowledge => KnowledgeTool(args),
                ToolVision => await VisionTool(args, sid, ct),
                ToolSearch => await WebSearchTool(args, ct),
                ToolResearch => await ResearchToolAsync(args, sid, ct),
                ToolFetch => await FetchUrlTool(args, ct),
            ToolRender => await RenderToolAsync(args, sid, ct),
                ToolDesign => await DesignToolAsync(args, sid, ct),
                ToolWorkflow => await WorkflowToolAsync(args, sid),
                ToolOpenFile => await OpenFileTool(args, sid),
                ToolReadFile => ReadFileTool(args, sid),
                ToolWriteFile => WriteFileTool(args, sid),
                ToolCheckpoint => CheckpointTool(args, sid),
                ToolWenxin => await WenxinToolAsync(args, ct).ConfigureAwait(false),
                ToolLocalAi => await LocalAiToolAsync(args, ct).ConfigureAwait(false),
                ToolRemember => RememberTool(args),
                ToolForget => ForgetTool(args),
                ToolSplit => SplitRunner == null
                    ? "「拆分任务」当前不可用（未接入子智能体执行器）。"
                    : await SplitRunner(args.GetRawText(), ct),
                ToolTodo => TodoTool(args, sid),
                _ => await CustomOrDefaultAsync(tool, args, sid, ct),
            };
        }
        catch (Exception ex)
        {
            return $"工具「{tool}」执行失败：{ex.Message}";
        }
    }

    /// <summary>工具名对不上内置的，就看看是不是 .dslt 自定义工具；都不是才报「未知工具」。</summary>
    private async Task<string> CustomOrDefaultAsync(string tool, JsonElement args, int sid, CancellationToken ct)
    {
        var t = _customTools.FirstOrDefault(x =>
            string.Equals(x.Name, tool, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.Id, tool, StringComparison.OrdinalIgnoreCase));
        if (t == null) return $"未知工具：{tool}";
        return await RunCustomToolAsync(t, args, sid, ct);
    }

    private async Task<string> RunCustomToolAsync(CustomTool t, JsonElement args, int sid, CancellationToken ct)
    {
        string entry = Path.Combine(t.Dir, t.Entry);
        if (!File.Exists(entry)) return $"自定义工具「{t.Name}」的入口脚本不见了：{entry}";

        string input = GetArg(args, "输入") ?? GetArg(args, "input") ?? GetArg(args, "参数") ?? "";

        string exe;
        var argv = new List<string>();
        switch (t.Runtime)
        {
            case "cmd":
                exe = "cmd.exe";
                argv.Add("/c"); argv.Add(entry);
                break;
            case "powershell":
                exe = "powershell.exe";
                argv.Add("-NoProfile"); argv.Add("-ExecutionPolicy"); argv.Add("Bypass");
                argv.Add("-File"); argv.Add(entry);
                break;
            case "node":
                exe = "node";
                argv.Add(entry);
                break;
            default:
                string? py = await FindPython3Async();
                if (py == null) return "系统里找不到 Python 3，跑不了这个自定义工具（或者把它改成 cmd 版）。";
                exe = py;
                argv.Add(entry);
                break;
        }
        if (input.Length > 0) argv.Add(input);

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = t.Dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            foreach (var s in argv) psi.ArgumentList.Add(s);
            psi.Environment["DEEPSLEEP_TOOL_INPUT"] = input;
            psi.Environment["DEEPSLEEP_TOOL_ID"] = t.Id;

            using var proc = Process.Start(psi);
            if (proc == null) return $"自定义工具「{t.Name}」启动失败。";
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(5));
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = await outTask.ConfigureAwait(false) ?? "";
            string stderr = await errTask.ConfigureAwait(false) ?? "";

            _lastToolFull = stdout.Length > 0 ? stdout : stderr;
            string res = stdout.Trim();
            if (proc.ExitCode != 0)
                return $"自定义工具「{t.Name}」退出码 {proc.ExitCode}。\n{(string.IsNullOrWhiteSpace(res) ? stderr : res)}";
            return res.Length == 0 ? $"自定义工具「{t.Name}」运行完了，但没有输出。" : res;
        }
        catch (OperationCanceledException) { return "自定义工具执行超时（5 分钟）。"; }
        catch (Exception ex) { return $"自定义工具执行失败：{ex.Message}"; }
    }

    /// <summary>查 deepsleep 知识库。极速模式直接拒绝：知识库检索会多一次往返并塞回长章节， 与「极速」的取舍冲突；</summary>
    private string KnowledgeTool(JsonElement args)
    {
        if (FastMode)
            return "极速模式不查阅知识库（保持响应速度）。当前系统提示词里已经带了工具参数与关键规则，请直接据此作答；" +
                   "需要 deepsleep 的完整规格/格式规范时，请提示用户关闭极速模式后再查。";
        string topic = GetArg(args, "主题") ?? GetArg(args, "topic") ??
                       GetArg(args, "课题") ?? GetArg(args, "关键词") ?? GetArg(args, "query") ?? "";
        var kb = Knowledge;
        if (kb.Count == 0)
            return "知识库为空：安装目录 assets/knowledge/ 下没找到内置文档。可把 .md / .txt 放进 data/knowledge/ 自建。";
        Log($"查知识库：主题={topic} 条目={kb.Count}");
        return KnowledgeBase.Query(kb, topic);
    }

    /// <summary>安装扩展包（.dslt / .dslp），和界面里点安装走同一套逻辑。</summary>
    private string InstallExtTool(JsonElement args)
    {
        string? path = GetArg(args, "路径") ?? GetArg(args, "path");
        if (string.IsNullOrWhiteSpace(path)) return "参数错误：缺少「路径」。";
        if (!File.Exists(path)) return $"文件不存在：{path}";
        var (_, msg, _) = ExtensionStore.Install(DataDir ?? "", path);
        return msg;
    }

    /// <summary>把目录打成扩展包（模型造完文件后调用；手搓的人也能用）。</summary>
    private string MakeExtTool(JsonElement args)
    {
        string? dir = GetArg(args, "目录") ?? GetArg(args, "dir");
        string? outp = GetArg(args, "输出") ?? GetArg(args, "out");
        string kind = (GetArg(args, "类型") ?? GetArg(args, "kind") ?? "tool").ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(outp))
            return "参数错误：需要「目录」和「输出」。";
        if (!Directory.Exists(dir)) return $"目录不存在：{dir}";
        string low = outp.ToLowerInvariant();
        if (!low.EndsWith(ExtensionStore.ToolExt) && !low.EndsWith(ExtensionStore.SkinExt))
            outp += (kind.StartsWith("skin") || kind.StartsWith("皮肤")) ? ExtensionStore.SkinExt : ExtensionStore.ToolExt;
        var (_, msg) = ExtensionStore.Pack(dir, outp);
        return msg;
    }

    /// <summary>「操作电脑」：执行一步鼠标/键盘动作 → 立刻截图 → 用视觉模型读屏 → 把结果交回给主模型决策。</summary>
    private async Task<string> ComputerTool(JsonElement args, int sid, CancellationToken ct)
    {
        string action = (GetArg(args, "动作") ?? GetArg(args, "action") ?? "截图").Trim();

        double Num(string cn, string en)
        {
            string? v = GetArg(args, cn) ?? GetArg(args, en);
            return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;
        }
        double x = Num("x", "x"), y = Num("y", "y");
        // relative 是原生 schema 里的 boolean（不是字符串），必须按有类型的值读；
        // 没传才默认 true（视觉模型给的就是 0~1 相对坐标）。
        bool relative = true;
        if (HasArg(args, "relative")) relative = TryGetBoolArg(args, "relative");
        else if (HasArg(args, "相对")) relative = TryGetBoolArg(args, "相对");
        string text = GetArg(args, "text") ?? GetArg(args, "文字") ?? GetArg(args, "文本") ?? "";
        string key = GetArg(args, "key") ?? GetArg(args, "按键") ?? "";
        int amount = (int)Num("amount", "数量");

        var (done, msg) = ComputerUse.Do(action, x, y, relative, text, key, amount);
        if (!done) return msg;

        // 给界面一点反应时间，再截图（点了按钮立刻截往往是旧画面）
        try { await Task.Delay(action is "截图" ? 80 : 450, ct).ConfigureAwait(false); } catch { }

        var (path, w, h) = ComputerUse.Shot(DataDir ?? "");
        if (path.Length == 0)
            return $"{msg}\n截图失败（可能是当前会话不在交互式桌面上，比如远程/服务会话）。";

        _lastImagePath = path;

        string visual = "";
        const string ask =
            "这是一张 Windows 屏幕截图。用简短中文回答，不要客套话：\n" +
            "① 现在是什么程序/界面（标题栏文字也读出来）；\n" +
            "② 主要可交互元素，每个都给出**相对百分比坐标**（把整张图当作 0~1，x 向右 y 向下），格式：名称(x,y)，最多 6 个；\n" +
            "③ 有没有弹窗、输入框、报错或加载中状态。";
        string? read = null;
        try
        {
            // 截图同样走 base64 内联：主模型能看图就直接读，不必依赖第二个 Key
            if (_api.Configured) read = await _api.AskImageAsync(path, ask, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(read) && _vision.Configured)
                read = await _vision.AnalyzeAsync(path, ask, ct).ConfigureAwait(false);
        }
        catch { }
        if (!string.IsNullOrWhiteSpace(read))
            visual = "\n\n屏幕内容（模型解读）：\n" + read.Trim();
        else
            visual = "\n\n（截图已保存，但当前模型不能读图：可以在 设置 → 图像理解 里配一个视觉模型作为兜底）";

        return $"{msg}。\n截图：{path}（图上 {w}×{h}，实际屏幕 {RemoteDesktop.ScreenWidth}×{RemoteDesktop.ScreenHeight}）" +
               visual +
               "\n\n下一步：需要点击就用 relative=true 传 0~1 的 x/y（模型给的坐标就是这个口径）。";
    }

    private string RememberTool(JsonElement args)
    {
        string? content = GetArg(args, "内容");
        if (string.IsNullOrWhiteSpace(content))
            return "参数错误：缺少「内容」。";
        int before = Memory.Entries.Count;
        Memory.Add(content);
        if (Memory.Entries.Count == before)
            return "该内容已存在或属于对话摘要，未新增画像记忆。";
        return $"已写入长期记忆：{content}\n当前共 {Memory.Entries.Count} 条记忆。";
    }

    private string ForgetTool(JsonElement args)
    {
        string? idx = GetArg(args, "序号");
        if (!int.TryParse(idx, out int n) || !Memory.RemoveAt(n))
            return "参数错误：序号无效。当前记忆：" + (string.IsNullOrWhiteSpace(Memory.AllText()) ? "（空）" : "\n" + Memory.AllText());
        Log($"已删除记忆 #{n}");
        return $"已删除第 {n} 条记忆。当前共 {Memory.Entries.Count} 条记忆。";
    }

    // ── 任务清单 ──────────────────────────────────────────────────────────────
    // 长任务最容易烂在「做到第三步忘了第一步说过什么」上。清单由模型自己维护，
    // 状态同时喂回系统提示词（每轮都在），界面上实时打勾 —— 三条链路都指同一份数据。

    /// <summary>清单写回：整份替换或只改一条，返回给模型看的进度文本。</summary>
    private string TodoTool(JsonElement args, int sid)
    {
        var list = _todos.TryGetValue(sid, out var cur) ? new List<TodoItem>(cur) : new List<TodoItem>();

        // 形式一：{"序号":2,"状态":"已完成"} —— 只改一条，弱模型最容易写对
        int index = ReadIndexArg(args);
        string? patchStatus = GetArg(args, "状态") ?? GetArg(args, "status");
        if (index > 0 && patchStatus != null)
        {
            if (index > list.Count)
                return $"参数错误：只有 {list.Count} 项，序号 {index} 越界。当前清单：\n" + RenderTodoList(list);
            string st = NormTodoStatus(patchStatus);
            list[index - 1] = list[index - 1] with { Status = st };
            return SaveTodos(sid, list, $"第 {index} 项 → {StatusLabel(st)}");
        }

        // 形式二：{"任务":[{内容,状态}, ...]} —— 整份覆盖
        JsonElement arr = default;
        if (args.ValueKind == JsonValueKind.Object)
            foreach (string key in new[] { "任务", "todos", "todo", "items", "清单", "steps" })
                if (args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array) { arr = v; break; }

        if (arr.ValueKind != JsonValueKind.Array)
            return "参数错误：需要 {\"任务\":[{\"内容\":\"...\",\"状态\":\"待办|进行中|已完成\"}]}，" +
                   "或者 {\"序号\":2,\"状态\":\"已完成\"} 只改一条。";

        var next = new List<TodoItem>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                string t = (el.GetString() ?? "").Trim();
                if (t.Length > 0) next.Add(new TodoItem(Clip(t, 200), "pending"));
                continue;
            }
            if (el.ValueKind != JsonValueKind.Object) continue;
            string text = FirstArg(el, "内容", "text", "content", "task", "标题", "title", "step") ?? "";
            text = text.Trim();
            if (text.Length == 0) continue;
            string st = NormTodoStatus(FirstArg(el, "状态", "status", "state"));
            next.Add(new TodoItem(Clip(text, 200), st));
        }

        if (next.Count == 0)
        {
            // 传空数组 = 清空清单（任务被取消、或换了个目标）
            _todos.TryRemove(sid, out _);
            TodoChanged?.Invoke(sid, Array.Empty<TodoItem>());
            return "任务清单已清空。";
        }

        return SaveTodos(sid, next, null);
    }

    /// <summary>落盘到内存 + 通知界面，并把进度摘要回给模型。</summary>
    private string SaveTodos(int sid, List<TodoItem> list, string? what)
    {
        // 同一时刻只留一条「进行中」：弱模型经常忘了把上一条收掉，进度面板会同时亮两行
        if (list.Count(t => t.IsActive) > 1)
        {
            int keep = list.FindIndex(t => t.IsActive);
            for (int i = 0; i < list.Count; i++)
                if (i != keep && list[i].IsActive) list[i] = list[i] with { Status = "pending" };
        }

        _todos[sid] = list;
        try { TodoChanged?.Invoke(sid, list); } catch { }

        int done = list.Count(t => t.IsDone);
        var sb = new StringBuilder();
        sb.Append(En ? $"Task list ({done}/{list.Count} done)" : $"任务清单（{done}/{list.Count} 已完成）");
        if (what != null) sb.Append(En ? $" · {what}" : $" · {what}");
        sb.Append('\n').Append(RenderTodoList(list));

        var active = list.FirstOrDefault(t => t.IsActive);
        if (active != null)
            sb.Append('\n').Append(En ? $"In progress: {active.Text}" : $"进行中：{active.Text}");
        else if (done < list.Count)
        {
            int nextIdx = list.FindIndex(t => !t.IsDone);
            sb.Append('\n').Append(En
                ? $"Nothing marked in progress. Mark step {nextIdx + 1} as 进行中 before working on it."
                : $"当前没有进行中的项。开始下一步前，先把第 {nextIdx + 1} 项标成「进行中」。");
        }
        sb.Append('\n').Append(En
            ? "The user already sees this list — do not repeat it in your reply."
            : "界面已经显示这份清单，回复里不要再复述。");
        return sb.ToString();
    }

    private static string RenderTodoList(IReadOnlyList<TodoItem> list)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < list.Count; i++)
        {
            string mark = list[i].Status switch { "done" => "[x]", "active" => "[~]", _ => "[ ]" };
            sb.Append(i + 1).Append(". ").Append(mark).Append(' ').Append(list[i].Text).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    private string StatusLabel(string s) => s switch
    {
        "done" => En ? "done" : "已完成",
        "active" => En ? "in progress" : "进行中",
        _ => En ? "pending" : "待办",
    };

    /// <summary>状态归一：模型给中文、英文、甚至 To do / DONE 都得认。</summary>
    private static string NormTodoStatus(string? raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant().Trim('[', ']', '（', '）', '(', ')', ' ');
        if (s.Length == 0) return "pending";
        if (s is "done" or "completed" or "complete" or "finished" or "ok" or "yes" or "true"
            or "已完成" or "完成" or "已做完" or "做完" or "好了" or "已办" or "✓" or "x") return "done";
        if (s is "active" or "in_progress" or "in-progress" or "inprogress" or "doing" or "running" or "current"
            or "进行中" or "正在做" or "在做" or "开始" or "开始做" or "处理中" or "~") return "active";
        if (s is "pending" or "todo" or "to do" or "to-do" or "open" or "waiting" or "next"
            or "待办" or "未开始" or "未完成" or "待处理" or "计划中") return "pending";
        // 兜底：按关键词猜（顺序要紧，「未完成」必须先于「完成」判掉）
        if (s.Contains("未完成") || s.Contains("没做") || s.Contains("待")) return "pending";
        if (s.Contains("完成") || s.Contains("done") || s.Contains("finish")) return "done";
        if (s.Contains("进行") || s.Contains("doing") || s.Contains("activ")) return "active";
        return "pending";
    }

    private static string? FirstArg(JsonElement obj, params string[] names)
    {
        foreach (string n in names)
        {
            if (obj.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        return null;
    }

    /// <summary>「序号」可能是数字也可能是字符串，两种都认。</summary>
    private static int ReadIndexArg(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return 0;
        foreach (string key in new[] { "序号", "index", "step", "id" })
        {
            if (!args.TryGetProperty(key, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int m)) return m;
        }
        return 0;
    }

    private async Task<string> CounterTool(JsonElement args, CancellationToken ct)
    {
        string? text = GetArg(args, "言论");
        if (string.IsNullOrWhiteSpace(text))
            return "参数错误：缺少「言论」。";

        string tone = (GetArg(args, "语气") ?? "") switch
        {
            "sharp" => "sharp",
            "default" => "default",
            "live" => "live",
            _ => RunMode == "boom" ? "sharp" : "live",
        };

        // 全面采用 GLM-4-Flash-250414 生成回怼；失败/未配置回退本地引擎
        if (_counterLlm.Configured)
        {
            string? llm = await _counterLlm.ChatAsync(CounterSystemPrompt, text, ct: ct);
            if (!string.IsNullOrWhiteSpace(llm))
                return $"回复（GLM-4-Flash）：\n{llm}";
        }

        int sid = _counterSid++;
        _counter.NewSession(sid);
        var r = _counter.Generate(text, sid, manual: "auto", tone: tone);
        return $"攻击类型：{r.CategoryName}（强度 {r.Aggression}/10）\n策略：{r.StrategyName}\n回复：\n{r.Response}";
    }

    private async Task<string> RunCommandTool(JsonElement args, int sid, CancellationToken ct)
    {
        string? cmd = GetArg(args, "命令");
        if (string.IsNullOrWhiteSpace(cmd))
            return "参数错误：缺少「命令」。";
        string? workDir = GetArg(args, "工作目录") ?? GetArg(args, "目录");
        if (!string.IsNullOrWhiteSpace(workDir) && !Directory.Exists(workDir))
            return $"工作目录不存在：{workDir}";

        // 拦截"命令行抓网页"：搜索类需求应走「网络搜索 / 深度研究」工具，而不是 curl 等
        if (LooksLikeWebFetch(cmd))
            return "检测到你在用命令行抓取网页。网页搜索/查资料请改用「网络搜索」或「深度研究」工具；" +
                   "如果该工具提示已关闭，请提醒用户打开联网搜索开关。不要用 curl / wget / Invoke-WebRequest / Python requests 等代替。";
        string? sandboxErr = Sandbox.CheckCommand(cmd);
        if (sandboxErr != null) return sandboxErr;

        // Windows 走 PowerShell（先设 UTF-8 输出防中文乱码），Linux / macOS 走 bash
        var psi = Platform.ShellStartInfo(cmd, workDir);

        Process? proc = null;
        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 " + Platform.ShellName);
            // 按字节解（见 Platform.ReadProcessOutputAsync）：老式程序吐 GBK，硬按 UTF-8 解会出乱码
            var stdoutTask = Platform.ReadProcessOutputAsync(proc.StandardOutput);
            var stderrTask = Platform.ReadProcessOutputAsync(proc.StandardError);
            var timeout = Task.Delay(TimeSpan.FromSeconds(CommandTimeoutSeconds), ct);
            if (await Task.WhenAny(proc.WaitForExitAsync(ct), timeout) == timeout)
            {
                try { proc.Kill(true); } catch { /* 忽略 */ }
                if (ct.IsCancellationRequested) return "命令已停止。";
                return $"命令执行超时（{CommandTimeoutSeconds} 秒），已终止。";
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            string result = string.Join("\n",
                new[] { stdout.Trim(), stderr.Trim() }.Where(s => s.Length > 0));
            if (proc.ExitCode != 0)
                result = $"（退出码 {proc.ExitCode}）\n" + result;
            string fullResult =
                $"命令：{cmd}\n工作目录：{(string.IsNullOrWhiteSpace(workDir) ? "（默认）" : workDir)}\n" +
                (string.IsNullOrWhiteSpace(result) ? "（命令无输出）" : result);
            _lastToolFull = Truncate(fullResult, MaxToolDisplay);
            return Truncate(fullResult, MaxToolOutput);
        }
        catch (OperationCanceledException)
        {
            try { proc?.Kill(true); } catch { /* 忽略 */ }
            return "命令已停止。";
        }
    }

    /// <summary>写并运行 Python 3 脚本：自动选择解释器、写入临时文件、运行并返回输出/报错。</summary>
    private async Task<string> PythonTool(JsonElement args, int sid, CancellationToken ct)
    {
        string? code = GetArg(args, "代码");
        string? file = GetArg(args, "文件");
        if (string.IsNullOrWhiteSpace(code) && string.IsNullOrWhiteSpace(file))
            return "参数错误：缺少「代码」（或「文件」）。";
        string? workDir = GetArg(args, "工作目录");
        if (!string.IsNullOrWhiteSpace(workDir) && !Directory.Exists(workDir))
            return $"工作目录不存在：{workDir}";
        string codeText = code ?? (File.Exists(file ?? "") ? File.ReadAllText(file!) : "");
        string? pySandbox = Sandbox.CheckPython(codeText);
        if (pySandbox != null) return pySandbox;

        string? py = await FindPython3Async();
        if (py == null)
            return "未找到 Python 3 解释器。请先安装 Python 3（或告知用户安装）。";

        if (string.IsNullOrWhiteSpace(code))
        {
            if (!File.Exists(file))
                return $"脚本文件不存在：{file}";
        }
        else
        {
            string dir = Path.Combine(Path.GetTempPath(), "agent_py");
            Directory.CreateDirectory(dir);
            file = Path.Combine(dir, $"agent_{Guid.NewGuid():N}.py");
            File.WriteAllText(file, code, new UTF8Encoding(false));
        }

        var psi = new ProcessStartInfo(py, $"\"{file}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!string.IsNullOrWhiteSpace(workDir)) psi.WorkingDirectory = workDir;

        Process? proc = null;
        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Python");
            // 同上：Python 在中文 Windows 上也可能按 GBK 写管道
            var stdoutTask = Platform.ReadProcessOutputAsync(proc.StandardOutput);
            var stderrTask = Platform.ReadProcessOutputAsync(proc.StandardError);
            var timeout = Task.Delay(TimeSpan.FromSeconds(120), ct);
            if (await Task.WhenAny(proc.WaitForExitAsync(ct), timeout) == timeout)
            {
                try { proc.Kill(true); } catch { /* 忽略 */ }
                if (ct.IsCancellationRequested) return $"Python 脚本已停止。脚本已保存：{file}";
                return $"Python 脚本执行超时（120 秒），已终止。脚本已保存：{file}";
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            string result = string.Join("\n",
                new[] { stdout.Trim(), stderr.Trim() }.Where(s => s.Length > 0));
            if (proc.ExitCode != 0)
                result = $"（退出码 {proc.ExitCode}）\n" + result;
            result = $"脚本：{file}\n" + result;
            _lastToolFull = Truncate(string.IsNullOrWhiteSpace(result) ? "（脚本无输出）" : result, MaxToolDisplay);
            return Truncate(string.IsNullOrWhiteSpace(result) ? "（脚本无输出）" : result, MaxToolOutput);
        }
        catch (OperationCanceledException)
        {
            try { proc?.Kill(true); } catch { /* 忽略 */ }
            return $"Python 脚本已停止。脚本已保存：{file}";
        }
    }

    /// <summary>查找可用的 Python 3 解释器（命令 + 常见安装路径，按顺序探测）。</summary>
    private static async Task<string?> FindPython3Async()
    {
        var candidates = Platform.IsWindows
            ? new List<string> { "py", "python3", "python" }
            : new List<string> { "python3", "python" };
        if (Platform.IsWindows)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var ver in new[] { "Python313", "Python312", "Python311", "Python310" })
            {
                string full = Path.Combine(local, "Programs", "Python", ver, "python.exe");
                if (File.Exists(full)) candidates.Add(full);
            }
        }
        else
        {
            foreach (var full in new[]
                     {
                         "/usr/bin/python3", "/usr/local/bin/python3", "/opt/homebrew/bin/python3",
                         "/usr/bin/python", "/opt/homebrew/bin/python",
                     })
                if (File.Exists(full)) candidates.Add(full);
        }

        foreach (var cand in candidates)
        {
            try
            {
                string args = cand == "py" ? "-3 --version" : "--version";
                var psi = new ProcessStartInfo(cand, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var proc = Process.Start(psi);
                if (proc == null) continue;
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                var exitTask = proc.WaitForExitAsync();
                if (await Task.WhenAny(exitTask, Task.Delay(3000)) != exitTask)
                {
                    try { proc.Kill(); } catch { /* 忽略 */ }
                    continue;
                }
                string v = (await outTask) + (await errTask);
                if (v.Contains("Python 3")) return cand;
            }
            catch { /* 尝试下一个候选 */ }
        }
        return null;
    }

    private static string Preview(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    /// <summary>判断命令是否在"用命令行抓网页"（应改用网络搜索 / 深度研究工具）。</summary>
    private static bool LooksLikeWebFetch(string cmd)
    {
        string c = cmd.ToLowerInvariant();
        // 全命令扫描抓网页特征（不只看开头，防 powershell -Command / cmd /c / python -c 绕过）
        if (Regex.IsMatch(c, @"\b(curl|wget|iwr|invoke-webrequest|invoke-restmethod)\b"))
            return true;
        if (Regex.IsMatch(c, @"\b(http|https)://") &&
            Regex.IsMatch(c, @"\b(requests|urllib|httpx|aiohttp|webrequest|download)\b"))
            return true;
        return false;
    }

    /// <summary>生成图片：调用 CogView-3-Flash，保存到本地并返回路径。</summary>
    private async Task<string> ImageTool(JsonElement args, int sid, CancellationToken ct)
    {
        string? prompt = GetArg(args, "提示词");
        if (string.IsNullOrWhiteSpace(prompt))
            return "参数错误：缺少「提示词」。";
        string? size = GetArg(args, "尺寸");

        if (!_image.Configured)
            return "图片生成不可用：请到设置 → 图像生成 里填写 CogView 的 API Key。";

        string? path = await _image.GenerateAsync(prompt, size, ct);
        if (path == null)
        {
            if (ct.IsCancellationRequested) return "图片生成已停止。";
            return "图片生成失败：接口返回异常，请检查图像 API Key/模型名，或稍后重试。";
        }

        _lastImagePath = path;
        return $"图片已生成并保存到：{path}\n提示词：{prompt}";
    }

    /// <summary>生成语音：DeepSeek /tools/tts（返回 PCM，这里补 WAV 头）或 OpenAI 兼容 /audio/speech。</summary>
    private async Task<string> SpeakTool(JsonElement args, CancellationToken ct)
    {
        string? text = GetArg(args, "文本");
        if (string.IsNullOrWhiteSpace(text)) return "参数错误：缺少「文本」。";
        if (VoiceMuted) return "现在开着静音（顶栏的喇叭图标），语音生成不会执行。让用户先关掉静音再试。";
        if (!_tts.Configured)
            return "语音生成不可用：登录 DeepSeek 账号会自动接上（/v1/tools/tts），"
                 + "也可以在设置 → 混合 Agent → 语音生成里填别家的 TTS 地址和 Key。";

        string? path = await _tts.SpeakAsync(text, GetArg(args, "音色"), ct).ConfigureAwait(false);
        if (path == null)
            return "语音生成失败：" + (string.IsNullOrWhiteSpace(_tts.LastError) ? "接口返回异常" : _tts.LastError);
        return $"语音已生成并保存到：{path}\n（{text.Trim().Length} 字）";
    }

    /// <summary>听录音：把本地音频交给语音识别，返回文字。</summary>
    private async Task<string> ListenTool(JsonElement args, CancellationToken ct)
    {
        string? path = GetArg(args, "音频路径");
        if (string.IsNullOrWhiteSpace(path)) return "参数错误：缺少「音频路径」。";
        if (!_asr.Configured)
            return "语音识别不可用：登录 DeepSeek 账号会自动接上（/v1/tools/asr）。";

        string? text = await _asr.TranscribeAsync(path.Trim(), ct).ConfigureAwait(false);
        if (text == null)
            return "识别失败：" + (string.IsNullOrWhiteSpace(_asr.LastError) ? "接口返回异常" : _asr.LastError);
        string dur = _asr.LastDurationMs > 0 ? $"{_asr.LastDurationMs / 1000.0:0.0} 秒" : "时长未知";
        return $"识别完成（{dur}）：\n{text}";
    }

    /// <summary>生成视频：CogVideoX-Flash（异步任务，最长等 10 分钟）。</summary>
    private async Task<string> VideoTool(JsonElement args, int sid, CancellationToken ct)
    {
        string? prompt = GetArg(args, "提示词");
        if (string.IsNullOrWhiteSpace(prompt))
            return "参数错误：缺少「提示词」。";
        string? size = GetArg(args, "尺寸");

        if (!_video.Configured)
            return "视频生成需要你自己的 API Key（内置免费 Key 不含视频额度的）。"
                 + "去设置 →  视频 绑定：可以先用你自己的图像 Key（同属智谱时通用），"
                 + "也可以填别家兼容地址 + Key。";

        string? path = await _video.GenerateAsync(prompt, size, ct);
        if (path == null)
        {
            if (ct.IsCancellationRequested) return "视频生成已停止。";
            return "视频生成失败：" + (string.IsNullOrWhiteSpace(_video.LastError)
                ? "接口返回异常，请检查视频 API 地址/模型名/Key。"
                : _video.LastError);
        }

        _lastVideoPath = path;
        return $"视频已生成并保存到：{path}\n提示词：{prompt}";
    }

    /// <summary>探测本机 Blender（内核首启用它把路径写进配置）。真正的连接状态在 Blender 连接器里， 工具执行也走连接器 —— 这里只保留探测，避免「工具」和「连接器」两套路径各判一次。</summary>
    public string? DetectBlender() => BlenderConnector.Detect(string.IsNullOrWhiteSpace(BlenderPath) ? null : BlenderPath);

    /// <summary>
    /// 看图：把本地图片转成 base64 直接塞进 API 请求参数（多模态），用当前配的主模型回答。
    /// 主模型不支持图片时才回退到独立视觉模型（设置 → 图像理解）。
    /// </summary>
    private async Task<string> VisionTool(JsonElement args, int sid, CancellationToken ct)
    {
        string? path = GetArg(args, "图片路径");
        if (string.IsNullOrWhiteSpace(path))
            return "参数错误：缺少「图片路径」。";
        path = path.Trim().Trim('"');
        if (!File.Exists(path))
            return $"图片不存在：{path}";
        string? question = GetArg(args, "问题");
        string ask = string.IsNullOrWhiteSpace(question)
            ? "请描述这张图片的内容；有文字就逐字读出来，有界面/图表就说明结构和关键信息。"
            : question!;

        // ① 首选：主模型 + base64 内联（一条普通请求，不依赖第二个 Key）
        string? mainErr = null;
        if (_api.Configured)
        {
            string? main = await _api.AskImageAsync(path, ask, ct);
            if (!string.IsNullOrWhiteSpace(main))
            {
                Log($"看图：主模型 {_api.Model} · base64 内联 · 图片 {new FileInfo(path).Length / 1024} KB");
                return $"图片：{path}\n识别结果：\n{main}";
            }
            if (ct.IsCancellationRequested) return "看图已停止。";
            mainErr = _api.LastError;
            Log($"看图：主模型失败（{mainErr}），尝试独立视觉模型");
        }

        // ② 兜底：独立视觉模型（有些网关的模型根本不收图）
        if (_vision.Configured)
        {
            string? result = await _vision.AnalyzeAsync(path, ask, ct);
            if (!string.IsNullOrWhiteSpace(result))
            {
                Log("看图：独立视觉模型 " + _vision.Model);
                return $"图片：{path}\n识别结果：\n{result}";
            }
            if (ct.IsCancellationRequested) return "看图已停止。";
        }

        if (!_api.Configured && !_vision.Configured)
            return "看图不可用：还没配置模型，请到设置 → API 里填好 Key。";
        return "看图失败：当前模型可能不支持图片输入" +
               (string.IsNullOrWhiteSpace(mainErr) ? "" : $"（{mainErr}）") +
               "。可以在 设置 → 图像理解 里配一个视觉模型作为兜底。";
    }

    /// <summary>调用随程序分发的爬虫脚本 tools\websearch.py 搜索（多引擎，无需 API Key）。</summary>
    private static async Task<List<SearchHit>?> SearchViaScriptAsync(string query, CancellationToken ct)
    {
        try
        {
            string script = Path.Combine(AppContext.BaseDirectory, "tools", "websearch.py");
            if (!File.Exists(script)) return null;
            string? py = await FindPython3Async();
            if (string.IsNullOrWhiteSpace(py)) return null;

            var psi = new ProcessStartInfo(py)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add("--json");
            psi.ArgumentList.Add("--limit");
            psi.ArgumentList.Add("8");
            psi.ArgumentList.Add(query);
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            using var proc = Process.Start(psi);
            if (proc == null) return null;
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { }
                if (ct.IsCancellationRequested) return null;
                return null;
            }
            string json = await outTask;
            _ = errTask;
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json)) return null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string engine = root.TryGetProperty("engine", out var eng) ? eng.GetString() ?? "" : "";
            if (!root.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var hits = new List<SearchHit>();
            foreach (var it in arr.EnumerateArray())
            {
                string title = it.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                string url = it.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                string snippet = it.TryGetProperty("snippet", out var s) ? s.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url)) continue;
                hits.Add(new SearchHit { Title = title, Url = url, Snippet = snippet, Engine = engine });
            }
            return hits.Count > 0 ? hits : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>深度研究：规划子查询 → 多轮搜索 → 抓取网页正文 → 让模型汇总成 Markdown 研究报告并保存到本地。</summary>
    private async Task<string> ResearchToolAsync(JsonElement args, int sid, CancellationToken ct)
    {
        if (!WebSearchEnabled)
            return "深度研究已关闭（ 联网搜索开关关闭）。请提醒用户打开开关。";
        string? topic = GetArg(args, "主题") ?? GetArg(args, "课题") ?? GetArg(args, "问题") ?? GetArg(args, "关键词");
        if (string.IsNullOrWhiteSpace(topic))
            return "参数错误：缺少「主题」。";
        topic = topic.Trim();
        int depth = 2;
        if (int.TryParse(GetArg(args, "深度") ?? GetArg(args, "depth"), out int d) ||
            TryGetIntArg(args, out d, "深度", "depth"))
            depth = Math.Clamp(d, 1, 3);
        string? outFile = GetArg(args, "输出文件") ?? GetArg(args, "文件");

        void Progress(string text) => ToolStarted?.Invoke(sid, ToolResearch + "·" + text);

        // ① 规划子查询
        Progress("正在规划研究步骤");
        var queries = await PlanSubQueriesAsync(topic, depth, ct);
        if (ct.IsCancellationRequested) return "深度研究已停止。";

        // ② 多轮搜索，跨查询去重
        var all = new List<SearchHit>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int cap = Math.Min(24, 6 * depth);
        for (int i = 0; i < queries.Count; i++)
        {
            if (ct.IsCancellationRequested) return "深度研究已停止。";
            Progress($"正在搜索 {i + 1}/{queries.Count}：{Clip(queries[i], 16)}");
            var hits = await SearchOnceAsync(queries[i], ct);
            if (hits == null) continue;
            foreach (var h in hits)
            {
                string key = string.IsNullOrWhiteSpace(h.Url) ? h.Title : h.Url;
                if (seen.Add(key)) all.Add(h);
            }
            if (all.Count >= cap) break;
        }
        if (all.Count == 0)
            return $"深度研究失败：围绕「{topic}」没有搜到任何网页（网络不可达或搜索被风控拦截）。请如实告知用户，不要编造结果。";

        // ③ 抓取正文（抓不到就跳过，最后用摘要兜底）
        int fetchCount = Math.Min(all.Count, depth >= 3 ? 6 : depth == 2 ? 4 : 3);
        var docs = new List<(SearchHit Hit, string Text)>();
        for (int i = 0; i < fetchCount; i++)
        {
            if (ct.IsCancellationRequested) return "深度研究已停止。";
            Progress($"正在阅读资料 {i + 1}/{fetchCount}：{Clip(all[i].Title, 16)}");
            try
            {
                string text = await WebCrawler.FetchTextAsync(all[i].Url, ct, 3000);
                if (text.Length >= 200) docs.Add((all[i], text));
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 单篇抓取失败不影响整体 */ }
        }

        // ④ 让模型汇总成报告
        Progress("正在撰写研究报告");
        string? report = await WriteResearchReportAsync(topic, queries, docs, all, ct);
        if (string.IsNullOrWhiteSpace(report)) report = FallbackReport(topic, queries, docs, all);

        // 报告正文属于上下文；只有真正落盘才申请文件写入权限。
        _lastToolFull = report;
        if (RunMode == "chat") return report;
        string dir = string.IsNullOrWhiteSpace(DataDir) ? Path.GetTempPath() : Path.Combine(DataDir, "research");
        string path = string.IsNullOrWhiteSpace(outFile)
            ? Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Slug(topic)}.md")
            : Path.GetFullPath(outFile);
        if (!await AuthorizeCapabilityAsync(sid, CapabilityWrite, $"保存研究报告：{path}", ct))
            return "未获得文件写入授权，报告未保存。\n\n" + report;
        string? writeError = Sandbox.CheckWritePath(path);
        if (writeError != null) return writeError + "\n\n" + report;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, report, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            return $"深度研究完成，但报告写盘失败（{ex.Message}）。报告正文如下：\n\n{Truncate(report, MaxToolOutput)}";
        }
        return $"深度研究完成（主题：{topic}；深度 {depth}；搜索 {queries.Count} 轮，命中 {all.Count} 条，精读 {docs.Count} 篇）\n" +
               $"报告已保存：{path}\n\n" + Truncate(report, MaxToolOutput);
    }

    /// <summary>用模型把研究主题拆成几个不同角度的搜索查询词；模型不可用时退化为启发式查询。</summary>
    private async Task<List<string>> PlanSubQueriesAsync(string topic, int depth, CancellationToken ct)
    {
        int want = depth >= 3 ? 5 : depth == 2 ? 4 : 2;
        var fallback = new List<string>
        {
            topic, topic + "最新进展", topic + "数据 事实", topic + "风险 争议", topic + "对比 案例",
        };
        try
        {
            string sys = "你是研究助理，负责把研究主题拆成互不重复的中文搜索查询词。只输出查询词，每行一个，不要编号、不要解释。";
            string user = $"研究主题：{topic}\n请给出 {want} 个从不同角度切入的搜索查询词（可覆盖：最新进展、数据与事实、风险与争议、对比或案例）。";
            string? r = await CallOnceAsync(sys, new List<ApiMsg> { new("user", user) }, ct, null);
            if (!string.IsNullOrWhiteSpace(r))
            {
                var list = new List<string>();
                foreach (var raw in r.Split('\n'))
                {
                    string q = Regex.Replace(raw.Trim(), @"^[\-\*\d\.、\)\s]+", "").Trim().Trim('"', '「', '」', '“', '”');
                    if (q.Length is >= 2 and <= 60 && !list.Contains(q)) list.Add(q);
                    if (list.Count >= want) break;
                }
                if (list.Count > 0)
                {
                    if (!list.Contains(topic)) list.Insert(0, topic);
                    return list.Take(want).ToList();
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 模型不可用 → 用启发式查询 */ }
        return fallback.Take(want).ToList();
    }

    /// <summary>把资料交给模型写成结构化研究报告；模型不可用返回 null（由 FallbackReport 兜底）。</summary>
    private async Task<string?> WriteResearchReportAsync(string topic, List<string> queries,
        List<(SearchHit Hit, string Text)> docs, List<SearchHit> all, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"研究主题：{topic}");
        sb.AppendLine("搜索轮次：" + string.Join(" / ", queries));
        sb.AppendLine();
        if (docs.Count > 0)
        {
            for (int i = 0; i < docs.Count; i++)
            {
                sb.AppendLine($"【资料 {i + 1}】{docs[i].Hit.Title}");
                sb.AppendLine($"链接：{docs[i].Hit.Url}");
                sb.AppendLine(docs[i].Text);
                sb.AppendLine();
            }
        }
        else
        {
            sb.AppendLine("（网页正文抓取失败，只有搜索摘要）");
            for (int i = 0; i < Math.Min(10, all.Count); i++)
            {
                sb.AppendLine($"【资料 {i + 1}】{all[i].Title}｜{all[i].Url}");
                if (!string.IsNullOrWhiteSpace(all[i].Snippet)) sb.AppendLine(all[i].Snippet);
                sb.AppendLine();
            }
        }
        string sys = "你是资深研究员。只依据给定资料写中文研究报告，禁止编造资料里没有的事实；资料不足的地方明确写「资料不足」。";
        string user =
            $"请基于下面的资料，围绕「{topic}」写一份 Markdown 研究报告，结构固定为：\n" +
            "## 摘要\n## 关键发现（3-6 条，每条标注依据的资料编号）\n## 详细分析\n## 风险与不确定性\n## 结论与建议\n## 参考来源（编号 + 标题 + 链接）\n" +
            "要求：引用资料用 [1][2] 这样的编号；不要编造；总长 800-2000 字；只输出报告本身，不要额外解释。\n\n" +
            Truncate(sb.ToString(), 16000);
        return await CallOnceAsync(sys, new List<ApiMsg> { new("user", user) }, ct, null);
    }

    /// <summary>模型汇总失败时的兜底报告：把抓到的资料直接整理成 Markdown。</summary>
    private static string FallbackReport(string topic, List<string> queries,
        List<(SearchHit Hit, string Text)> docs, List<SearchHit> all)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {topic} · 研究报告（原始资料汇总）");
        sb.AppendLine();
        sb.AppendLine($">模型汇总不可用，以下为工具直接整理的结果：命中 {all.Count} 条，精读 {docs.Count} 篇。");
        sb.AppendLine();
        sb.AppendLine("## 搜索轮次");
        foreach (var q in queries) sb.AppendLine($"- {q}");
        sb.AppendLine();
        sb.AppendLine("## 精读资料");
        if (docs.Count == 0) sb.AppendLine("（正文抓取失败，见下方搜索结果）");
        for (int i = 0; i < docs.Count; i++)
        {
            sb.AppendLine($"### [{i + 1}] {docs[i].Hit.Title}");
            sb.AppendLine(docs[i].Hit.Url);
            sb.AppendLine();
            sb.AppendLine(Truncate(docs[i].Text, 700));
            sb.AppendLine();
        }
        var read = new HashSet<string>(docs.Select(x => x.Hit.Url), StringComparer.OrdinalIgnoreCase);
        sb.AppendLine("## 其他搜索结果");
        int n = docs.Count;
        foreach (var h in all.Where(x => !read.Contains(x.Url)).Take(12))
        {
            n++;
            sb.AppendLine($"- [{n}] {h.Title}｜{h.Url}");
            if (!string.IsNullOrWhiteSpace(h.Snippet)) sb.AppendLine($"  {Truncate(h.Snippet, 160)}");
        }
        return sb.ToString();
    }

    /// <summary>把主题变成安全的文件名片段。</summary>
    private static string Slug(string topic)
    {
        string s = Regex.Replace(topic, @"[\\/:*?""<>|\s]+", "-").Trim('-');
        if (s.Length > 40) s = s[..40];
        return string.IsNullOrWhiteSpace(s) ? "research" : s;
    }

    /// <summary>短文本裁剪（用于进度提示）。</summary>
    private static string Clip(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s ?? "" : s[..max] + "…";

    /// <summary>网络搜索：内置多引擎爬虫（Bing → 搜狗 → 360 → DuckDuckGo），无需 API Key。</summary>
    private async Task<string> WebSearchTool(JsonElement args, CancellationToken ct)
    {
        if (!WebSearchEnabled)
            return "网络搜索已关闭。请提醒用户打开 AI 助手页的联网搜索开关。";
        string? q = GetArg(args, "关键词");
        if (string.IsNullOrWhiteSpace(q))
            return "参数错误：缺少「关键词」。";

        var hits = await SearchOnceAsync(q, ct) ?? new List<SearchHit>();
        string engine = hits.FirstOrDefault()?.Engine ?? "";
        if (hits.Count == 0)
            return $"搜索「{q}」失败：Bing / 搜狗 / 360 / DuckDuckGo 都没能返回结果，" +
                   "可能是网络不可达或全部被风控拦截。请如实告知用户搜索失败，不要编造结果。";

        var sb = new StringBuilder($"搜索结果（{q}｜来源：{engine}）：\n");
        for (int i = 0; i < hits.Count; i++)
        {
            sb.AppendLine($"{i + 1}. {hits[i].Title}");
            sb.AppendLine($"   {hits[i].Url}");
            if (!string.IsNullOrEmpty(hits[i].Snippet))
                sb.AppendLine($"   {Truncate(hits[i].Snippet, 160)}");
        }
        return Truncate(sb.ToString(), MaxToolOutput);
    }

    /// <summary>抓取网页：下载 URL 并提取正文文本（去标签、限长），可阅读搜索结果指向的文章。</summary>
    /// <summary>渲染图片：网址（或一段 HTML）→ PNG，落在 data\render 下。</summary>
    private async Task<string> RenderToolAsync(JsonElement args, int sid, CancellationToken ct)
    {
        string? url = GetArg(args, "网址") ?? GetArg(args, "url") ?? GetArg(args, "链接");
        string? html = GetArg(args, "HTML") ?? GetArg(args, "html");
        string? outPath = GetArg(args, "输出") ?? GetArg(args, "路径") ?? GetArg(args, "path");
        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(html))
            return "参数错误：需要「网址」或「HTML」其中之一（要渲染网页给网址，要渲染自己写的页面给 HTML）。";
        if (!string.IsNullOrWhiteSpace(url) &&
            !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return "参数错误：网址必须以 http:// 或 https:// 开头。";

        int w = TryGetIntArg(args, out int wv, "宽度", "width") ? wv : 1280;
        int h = TryGetIntArg(args, out int hv, "高度", "height") ? hv : 1600;
        if (w <= 0) w = 1280;
        if (h <= 0) h = 1600;
        string dir = string.IsNullOrWhiteSpace(DataDir) ? Path.Combine(Path.GetTempPath(), "deepsleep-render")
                                                       : Path.Combine(DataDir, "render");
        Directory.CreateDirectory(dir);
        if (string.IsNullOrWhiteSpace(outPath))
            outPath = Path.Combine(dir, "shot-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png");

        var r = await PageRenderer.ShotAsync(url ?? "", html, outPath, w, h, null, ct).ConfigureAwait(false);
        if (!r.Ok) return "渲染失败：" + r.Error;
        return $"已渲染成图片：{r.Path}\n（尺寸 {r.Width}×{r.Height}；需要读内容就用「看图」工具打开这个路径）";
    }

    /// <summary>设计稿：HTML 落盘 + 按预设尺寸渲染预览 + 登记版本。设计模式的主产出通道。</summary>
    private async Task<string> DesignToolAsync(JsonElement args, int sid, CancellationToken ct)
    {
        string name = (GetArg(args, "名称") ?? GetArg(args, "name") ?? "").Trim();
        string html = GetArg(args, "HTML") ?? GetArg(args, "html") ?? "";
        string size = (GetArg(args, "尺寸") ?? GetArg(args, "size") ?? "").Trim();
        string note = (GetArg(args, "备注") ?? GetArg(args, "note") ?? "").Trim();
        if (name.Length == 0) return "参数错误：缺少「名称」（给这份设计稿起个名字，同名会自动递增版本）。";
        if (html.Trim().Length == 0) return "参数错误：缺少「HTML」（要产出的完整页面源码，含内联 CSS）。";

        (int w, int h) = ParseDesignSize(size);
        string dataDir = string.IsNullOrWhiteSpace(DataDir)
            ? Path.Combine(Path.GetTempPath(), "deepsleep-design") : DataDir;
        string slug = DesignStore.SlugOf(name);
        var list = DesignStore.Load(dataDir);
        int ver = DesignStore.NextVersion(list, sid, slug);

        string dir = Path.Combine(DesignStore.RootOf(dataDir), sid.ToString(), slug);
        Directory.CreateDirectory(dir);
        string htmlPath = Path.Combine(dir, $"v{ver}.html");
        string pngPath = Path.Combine(dir, $"v{ver}.png");
        string doc = EnsureHtmlDoc(html);
        File.WriteAllText(htmlPath, doc, new UTF8Encoding(false));

        string warn = "";
        try
        {
            var r = await PageRenderer.ShotAsync("", doc, pngPath, w, h, null, ct).ConfigureAwait(false);
            if (!r.Ok)
            {
                warn = "\n（预览渲染失败：" + r.Error + "；HTML 已保存，可稍后重试或改用「渲染图片」）";
                pngPath = "";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            warn = "\n（预览渲染失败：" + ex.Message + "；HTML 已保存）";
            pngPath = "";
        }

        var rec = new DesignRecord
        {
            Id = Guid.NewGuid().ToString("N")[..10],
            Sid = sid,
            Name = name,
            Slug = slug,
            Version = ver,
            HtmlPath = htmlPath,
            PngPath = pngPath,
            Width = w,
            Height = h,
            Note = note,
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        list.Add(rec);
        DesignStore.Save(dataDir, list);
        try { DesignAdded?.Invoke(sid, rec); } catch { }

        var sb = new StringBuilder();
        sb.Append($"设计稿已生成：{name} v{ver}（{w}×{h}）");
        sb.Append("\n- 预览图：").Append(pngPath.Length > 0 ? pngPath : "（渲染失败）");
        sb.Append("\n- 源文件：").Append(htmlPath);
        sb.Append(warn);
        sb.Append($"\n继续改这一版时仍用「设计稿」并给同一个名称「{name}」，会自动存成 v{ver + 1}，旧版本保留可回看。");
        return sb.ToString();
    }

    /// <summary>
    /// 视频工作流：模型把结构说出来，这里负责落成画布节点。
    /// 节点坐标没给就按连线层级自动排版（左→右、同层往下叠），所以「布置」不需要模型算坐标。
    /// 只搭图，不花钱：真正生成要用户点运行，或模型再调一次 操作=运行。
    /// </summary>
    private async Task<string> WorkflowToolAsync(JsonElement args, int sid)
    {
        string action = ArgOf(args, "操作", "action").Trim();
        if (action.Length == 0) action = "布置";
        string name = ArgOf(args, "名称", "name").Trim();
        string dataDir = string.IsNullOrWhiteSpace(DataDir)
            ? Path.Combine(Path.GetTempPath(), "deepsleep-workflow") : DataDir;

        string? wid = null;
        try { wid = ActiveWorkflowId?.Invoke(sid); } catch { }

        WorkflowDoc? doc = string.IsNullOrWhiteSpace(wid) ? null : WorkflowStore.Get(dataDir, sid, wid!);
        if (doc == null && name.Length == 0)
            doc = WorkflowStore.Load(dataDir, sid).FirstOrDefault();
        if (doc == null)
            doc = new WorkflowDoc { Id = "wf_" + Guid.NewGuid().ToString("N")[..10], Sid = sid, Name = "AI 工作流" };
        if (name.Length > 0) doc.Name = name;

        // ---- 运行 / 导出 / 清空 ----
        if (action is "运行" or "run")
        {
            if (WorkflowAction == null) return "这个环境不能直接运行：让用户点画布顶部的「生成片段」。";
            WorkflowStore.Save(dataDir, doc);
            return await WorkflowAction(sid, doc.Id, "run").ConfigureAwait(false);
        }
        if (action is "导出" or "export")
        {
            if (WorkflowAction == null) return "这个环境不能直接导出：让用户点画布顶部的「导出成片」。";
            return await WorkflowAction(sid, doc.Id, "export").ConfigureAwait(false);
        }
        if (action is "清空" or "clear")
        {
            doc.Nodes.Clear();
            doc.Edges.Clear();
            WorkflowStore.Save(dataDir, doc);
            try { WorkflowBuilt?.Invoke(sid, doc); } catch { }
            return $"画布已清空（工作流「{doc.Name}」）。";
        }

        // ---- 布置节点 ----
        var items = new List<JsonElement>();
        if (args.ValueKind == JsonValueKind.Object)
        {
            JsonElement arr;
            if ((args.TryGetProperty("节点", out arr) || args.TryGetProperty("nodes", out arr)) &&
                arr.ValueKind == JsonValueKind.Array)
                foreach (var e in arr.EnumerateArray()) items.Add(e);
        }
        if (items.Count == 0) return "参数错误：缺少「节点」数组（至少一个 脚本 / 图片 / 视频 / 素材 / 代码 / 成片）。";
        if (items.Count > 24) items = items.Take(24).ToList();

        var add = new List<WfNode>();
        foreach (var el in items)
        {
            string type = MapWfType(ArgOf(el, "类型", "type"));
            if (type.Length == 0) continue;
            int defDur = type == WfNodeType.Clip ? 3 : 5;
            var n = new WfNode
            {
                Id = "n" + Guid.NewGuid().ToString("N")[..8],
                Type = type,
                Text = ArgOf(el, "文本", "脚本", "text").Trim(),
                Prompt = ArgOf(el, "提示词", "prompt").Trim(),
                Code = ArgOf(el, "代码", "脚本代码", "code", "python").Trim(),
                Cmd = ArgOf(el, "渲染命令", "命令", "cmd", "command", "render").Trim(),
                Path = ArgOf(el, "图片", "路径", "素材", "视频", "入口", "html", "path", "image", "media", "clip").Trim().Trim('"'),
                Ratio = ArgOf(el, "比例", "ratio").Trim(),
                Model = ArgOf(el, "模型", "model").Trim(),
                Duration = (int)ArgNum(el, defDur, "时长", "duration"),
            };
            if (n.Ratio.Length == 0) n.Ratio = "16:9";
            if (n.Duration <= 0) n.Duration = defDur;
            n.X = ArgNum(el, 0, "x", "X");
            n.Y = ArgNum(el, 0, "y", "Y");
            if (type == WfNodeType.Output) { n.Prompt = ""; n.Text = ""; }
            add.Add(n);
        }
        if (add.Count == 0) return "参数错误：节点的「类型」一个都没认出来（只支持 脚本 / 图片 / 视频 / 素材 / 代码 / 成片）。";

        // ---- 连线（下标 → 节点 id），顺便校验口对不对 ----
        var links = new List<(int from, int to, string port)>();
        if (args.ValueKind == JsonValueKind.Object)
        {
            JsonElement arr;
            if ((args.TryGetProperty("连线", out arr) || args.TryGetProperty("edges", out arr)) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    int a = (int)ArgNum(el, -1, "从", "from");
                    int b = (int)ArgNum(el, -1, "到", "to");
                    if (a < 0 || b < 0 || a >= add.Count || b >= add.Count || a == b) continue;
                    string port = MapWfPort(ArgOf(el, "口", "port"));
                    // 素材（视频 / 图片）既能进成片的「视频」口，图片素材也能当首帧
                    bool fits = port == "first"
                        ? add[a].Type is WfNodeType.Image or WfNodeType.Clip
                        : port == "video"
                            ? add[a].Type is WfNodeType.Video or WfNodeType.Clip or WfNodeType.Code
                            : add[a].Type == WfNodeType.Text;
                    if (!fits) continue;                   // 接错的口不画，免得画布上出现无效线
                    links.Add((a, b, port));
                }
            }
        }

        // ---- 自动排版：按层级从左往右，同层往下叠 ----
        bool placed = add.Any(x => x.X != 0 || x.Y != 0);
        if (!placed)
        {
            var level = new int[add.Count];
            for (int round = 0; round < add.Count; round++)
                foreach (var e in links) level[e.to] = Math.Max(level[e.to], level[e.from] + 1);
            double baseX = doc.Nodes.Count > 0 ? doc.Nodes.Max(x => x.X) + 320 : 90;
            var row = new int[add.Count + 2];
            for (int k = 0; k < add.Count; k++)
            {
                int lv = Math.Min(level[k], add.Count);
                add[k].X = baseX + lv * 300;
                add[k].Y = 90 + row[lv] * 235;
                row[lv]++;
            }
        }

        doc.Nodes.AddRange(add);
        foreach (var e in links)
            doc.Edges.Add(new WfEdge { From = add[e.from].Id, To = add[e.to].Id, Port = e.port });
        WorkflowStore.Save(dataDir, doc);
        try { WorkflowBuilt?.Invoke(sid, doc); } catch { }

        // ---- 给模型一份能复述的结果 ----
        var sb = new StringBuilder();
        sb.Append($"已把 {add.Count} 个节点摆到工作流「{doc.Name}」（现在共 {doc.Nodes.Count} 个节点、{doc.Edges.Count} 条连线）。");
        for (int k = 0; k < add.Count; k++)
        {
            string t = add[k].Type switch
            {
                WfNodeType.Text => "脚本",
                WfNodeType.Image => "图片",
                WfNodeType.Video => "视频",
                WfNodeType.Clip => "素材",
                WfNodeType.Code => "代码动画",
                _ => "成片",
            };
            string detail = add[k].Type switch
            {
                WfNodeType.Text => WfClip(add[k].Text, 40),
                WfNodeType.Image => Path.GetFileName(add[k].Path ?? ""),
                WfNodeType.Clip => Path.GetFileName(add[k].Path ?? "") + (add[k].Duration > 0 ? $" · {add[k].Duration}s" : ""),
                WfNodeType.Code => WfClip(FirstLine(add[k].Code), 40) + (add[k].Duration > 0 ? $" · {add[k].Duration}s" : ""),
                WfNodeType.Video => WfClip(string.IsNullOrWhiteSpace(add[k].Prompt) ? "（取上游脚本）" : add[k].Prompt, 40)
                                    + (add[k].Duration > 0 ? $" · {add[k].Duration}s" : ""),
                _ => "",
            };
            sb.Append($"\n- {k + 1}. {t}" + (detail.Length > 0 ? "：" + detail : ""));
        }
        if (links.Count > 0)
            sb.Append("\n连线：" + string.Join("、", links.Select(e =>
                $"{e.from + 1}→{e.to + 1}（{WfPortCn(e.port)}）")));
        sb.Append("\n节点已经在画布上了，用户能直接拖、改、连。要真出片：调本工具「操作=运行」，或让用户点画布上的「运行」。");
        return sb.ToString();
    }

    private static string ArgOf(JsonElement o, params string[] keys)
    {
        if (o.ValueKind != JsonValueKind.Object) return "";
        foreach (string k in keys)
        {
            if (o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? "";
        }
        foreach (var p in o.EnumerateObject())
            foreach (string k in keys)
                if (string.Equals(p.Name, k, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString() ?? "";
        return "";
    }

    private static double ArgNum(JsonElement o, double fallback, params string[] keys)
    {
        if (o.ValueKind != JsonValueKind.Object) return fallback;
        foreach (string k in keys)
        {
            if (!o.TryGetProperty(k, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out double s)) return s;
        }
        return fallback;
    }

    private static string MapWfType(string s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "脚本" or "文字" or "文本" or "提示词" or "text" or "script" or "prompt" => WfNodeType.Text,
        "图片" or "参考图" or "首帧" or "image" or "img" => WfNodeType.Image,
        "视频" or "镜头" or "video" or "shot" => WfNodeType.Video,
        "素材" or "片段" or "剪辑" or "视频素材" or "图片素材" or "clip" or "media" => WfNodeType.Clip,
        "代码" or "代码动画" or "动画" or "程序动画" or "code" or "anim" or "animation" => WfNodeType.Code,
        "成片" or "输出" or "output" or "export" => WfNodeType.Output,
        _ => "",
    };

    private static string MapWfPort(string s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "首帧" or "first" or "image" or "first_frame" => "first",
        "视频" or "video" => "video",
        "提示词" or "文本" or "text" or "prompt" => "text",
        _ => "text",
    };

    private static string WfPortCn(string port) => port == "first" ? "首帧" : port == "video" ? "视频" : "提示词";

    private static string WfClip(string s, int n)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= n ? s : s[..n] + "…";
    }

    /// <summary>代码节点在回执里只露第一行（import 那行），够对得上号。</summary>
    private static string FirstLine(string s)
    {
        s = (s ?? "").Trim();
        int i = s.IndexOf('\n');
        return i > 0 ? s[..i].Trim() : s;
    }

    /// <summary>尺寸预设：模型可以直接写「手机 / 海报 / 方图 / 长图」，也可以写 1080x1440。</summary>
    private static (int w, int h) ParseDesignSize(string s)
    {
        string t = (s ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0) return (1440, 900);
        if (t.Contains("手机") || t.Contains("mobile") || t.Contains("phone")) return (390, 844);
        if (t.Contains("海报") || t.Contains("poster")) return (1080, 1440);
        if (t.Contains("方图") || t.Contains("square") || t.Contains("封面")) return (1080, 1080);
        if (t.Contains("长图") || t.Contains("long")) return (1080, 2400);
        if (t.Contains("桌面") || t.Contains("网页") || t.Contains("desktop") || t.Contains("web")) return (1440, 900);
        var m = System.Text.RegularExpressions.Regex.Match(t, @"(\d{2,4})\s*[x×*]\s*(\d{2,4})");
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, out int w) && int.TryParse(m.Groups[2].Value, out int h) &&
            w > 0 && h > 0)
            return (Math.Clamp(w, 320, 2400), Math.Clamp(h, 240, 6000));
        return (1440, 900);
    }

    /// <summary>模型常常只给一段 &lt;div&gt;：补成完整文档，并塞一份「不至于难看」的基础样式（不覆盖它自己的样式）。</summary>
    private static string EnsureHtmlDoc(string html)
    {
        string h = (html ?? "").Trim();
        if (h.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ||
            h.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            return h;
        return "<!doctype html>\n<html lang=\"zh-CN\">\n<head>\n<meta charset=\"utf-8\">\n" +
               "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n" +
               "<style>\n*{box-sizing:border-box}html,body{margin:0;padding:0}\n" +
               "body{font-family:-apple-system,'Segoe UI','Microsoft YaHei',system-ui,sans-serif;" +
               "-webkit-font-smoothing:antialiased;}\nimg{max-width:100%}\n</style>\n</head>\n<body>\n" +
               h + "\n</body>\n</html>";
    }

    private async Task<string> FetchUrlTool(JsonElement args, CancellationToken ct)
    {
        string? url = GetArg(args, "网址") ?? GetArg(args, "url");
        if (string.IsNullOrWhiteSpace(url))
            return "参数错误：缺少「网址」。";
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "参数错误：网址必须以 http:// 或 https:// 开头。";
        try
        {
            string text = await WebCrawler.FetchTextAsync(url, ct, 8000);
            // 正文之外再渲染一张截图：JS 页面抓不到文字时，图里还有内容可看
            string shot = await ShotForFetchAsync(url, ct).ConfigureAwait(false);
            string tail = shot.Length > 0 ? "\n\n页面截图：" + shot + "（需要看版面/图表就调「看图」打开它）" : "";
            if (string.IsNullOrWhiteSpace(text))
                return $"抓取「{url}」成功，但没有提取到可见文本（可能是 JS 渲染页面或非 HTML 内容）。" + tail;
            return $"网页内容（{url}）：\n{text}" + tail;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return "抓取网页已停止。";
        }
        catch (Exception ex)
        {
            return $"抓取「{url}」失败：{ex.Message}";
        }
    }

    /// <summary>抓取网页时顺手截一张图；浏览器缺失/渲染失败就返回空串（不影响正文抓取）。</summary>
    private async Task<string> ShotForFetchAsync(string url, CancellationToken ct)
    {
        try
        {
            if (PageRenderer.FindBrowser() == null) return "";
            string dir = string.IsNullOrWhiteSpace(DataDir) ? Path.Combine(Path.GetTempPath(), "deepsleep-render")
                                                           : Path.Combine(DataDir, "render");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "page-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
            var r = await PageRenderer.ShotAsync(url, null, path, 1280, 1600, null, ct).ConfigureAwait(false);
            return r.Ok ? r.Path : "";
        }
        catch { return ""; }
    }

    private string ReadFileTool(JsonElement args, int sid)
    {
        string? path = GetArg(args, "路径");
        if (string.IsNullOrWhiteSpace(path))
            return "参数错误：缺少「路径」。";
        if (!File.Exists(path))
            return $"文件不存在：{path}";
        string content = File.ReadAllText(path, Encoding.UTF8);
        // 读过了才允许覆盖它（见 WriteFileTool 的「读后写」检查）
        MarkRead(sid, path);
        return Truncate($"文件：{path}（{content.Length} 字符）\n\n{content}", MaxToolOutput);
    }

    /// <summary>记下「这个会话读过这个文件」。</summary>
    private void MarkRead(int sid, string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            lock (_readGate)
            {
                if (!_readPaths.TryGetValue(sid, out var set))
                    _readPaths[sid] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(full);
            }
        }
        catch { }
    }

    private bool HasRead(int sid, string full)
    {
        lock (_readGate)
            return _readPaths.TryGetValue(sid, out var set) && set.Contains(full);
    }

    /// <summary>写入文件给界面看的明细：路径 + 写进去的内容。</summary>
    private static string WriteFileDetail(JsonElement args)
    {
        string? path = GetArg(args, "路径");
        if (string.IsNullOrWhiteSpace(path)) return "";
        string content = GetArg(args, "内容") ?? "";
        return "路径：" + path + "\n" + Truncate(content, MaxToolOutput);
    }

    /// <summary>
    /// 写入 / 覆盖文本文件。两道闸：
    ///   1) 读后写 —— 已存在的文件、这个会话没读过、又没显式 declaration「覆盖」→ 拒绝，让模型先读原文。
    ///      没有这道闸，模型几行覆盖就把用户几千行的文件抹了，而且它自己是不知道的。
    ///   2) 检查点 —— 覆盖前先把原样存一份，新建也记一格；写坏了能用「检查点」退回。
    /// </summary>
    private string WriteFileTool(JsonElement args, int sid)
    {
        string? path = GetArg(args, "路径");
        string? content = GetArg(args, "内容") ?? "";
        if (string.IsNullOrWhiteSpace(path))
            return "参数错误：缺少「路径」。";
        string? wb = Sandbox.CheckWritePath(path);
        if (wb != null) return wb;
        string full = Path.GetFullPath(path);
        bool existed = File.Exists(full);
        bool force = TryGetBoolArg(args, "覆盖") || TryGetBoolArg(args, "force") ||
                     TryGetBoolArg(args, "overwrite");

        if (existed && !force && Checkpoints != null && !HasRead(sid, full))
            return $"「{full}」已经存在，这个会话里还没读过它，不能直接整段覆盖。" +
                   $"盲写的后果是原文被全部抹掉，而你并不知道原来有多少内容。请先「读取文件」看一遍再改；" +
                   $"如果确实要整段重写（例如这个文件本来就是你刚生成的），在参数里加 \"覆盖\":true。";

        string cp = "";
        if (Checkpoints != null)
        {
            var e = Checkpoints.Snapshot(sid, full, ToolWriteFile, out string note);
            cp = e != null
                ? $"（检查点 #{e.Seq}，写坏了可以用「检查点」{e.Seq} 退回）"
                : (string.IsNullOrEmpty(note) ? "" : "（" + note + "）");
        }

        string? parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(full, content, new UTF8Encoding(false));
        MarkRead(sid, full);   // 刚写的内容等于读过了，后续再改不用重复读
        return $"已写入：{full}（{content.Length} 字符，{(existed ? "覆盖" : "新建")}）{cp}";
    }

    /// <summary>检查点工具：列表 / 回退 / 清理。</summary>
    private string CheckpointTool(JsonElement args, int sid)
    {
        if (Checkpoints == null)
            return "检查点功能当前没有启用（这个宿主没配 CheckpointStore），只能靠 git 之类的版本控制兜底。";
        string op = (GetArg(args, "操作") ?? GetArg(args, "action") ?? "列表").Trim();
        int seq = 0;
        TryGetIntArg(args, out seq, "序号", "seq", "index", "第几格");
        if (op.Contains('清'))
            return Checkpoints.Clear(sid);
        if (op.Contains("回退") || op.Contains("恢复") || op.Contains("撤回") || op.Contains("撤销"))
            return Checkpoints.Restore(sid, seq);
        return Checkpoints.Describe(sid);
    }

    /// <summary>用系统默认程序打开文件。可执行 / 脚本类文件（打开即运行）不再被沙箱一刀切拦掉： work 模式先弹一次确认，boom 模式直接放行。</summary>
    private async Task<string> OpenFileTool(JsonElement args, int sid)
    {
        string? path = GetArg(args, "路径");
        if (string.IsNullOrWhiteSpace(path))
            return "参数错误：缺少「路径」。";
        if (!File.Exists(path))
            return $"文件不存在：{path}";

        string full = Path.GetFullPath(path);
        bool runsCode = Sandbox.IsExecutableLike(full);
        try
        {
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
            return runsCode ? $"已启动：{full}" : $"已用系统默认程序打开：{full}";
        }
        catch (Exception ex)
        {
            return $"打开文件失败：{ex.Message}";
        }
    }

    /// <summary>读取数字型参数（模型有时把「深度」写成数字而不是字符串）。</summary>
    private static bool TryGetIntArg(JsonElement args, out int value, params string[] names)
    {
        value = 0;
        if (args.ValueKind != JsonValueKind.Object) return false;
        foreach (var n in names)
        {
            if (!args.TryGetProperty(n, out var el)) continue;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
            {
                value = v;
                return true;
            }
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int vs))
            {
                value = vs;
                return true;
            }
        }
        return false;
    }

    private static string? GetArg(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;
        if (!args.TryGetProperty(name, out var el))
        {
            // 原生工具调用里模型偶尔会把键写成大写（X / Y / Text），别因为这个丢参数
            foreach (var p in args.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { el = p.Value; break; }
        }
        // 关键修复：原生 function calling 传的 x/y/amount/序号是 JSON number，relative 是 bool。
        // 以前这里只认 string，于是一律返回 null → 坐标永远是 (0,0)，鼠标根本不动。
        // 标量统一转成文本再交给各工具自己的 TryParse；对象/数组仍不当普通参数。
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => el.GetRawText(),
            _ => null,
        };
    }

    private static bool HasArg(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out _);

    /// <summary>布尔参数，兼容 true / "true" / 1 / "是" 几种写法（模型经常把布尔写成字符串）。</summary>
    private static bool TryGetBoolArg(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var el)) return false;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => el.TryGetInt32(out int n) && n != 0,
            JsonValueKind.String => IsTruthy(el.GetString()),
            _ => false,
        };
        static bool IsTruthy(string? s)
            => !string.IsNullOrWhiteSpace(s) &&
               (s.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("1", StringComparison.Ordinal) ||
                s.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("是", StringComparison.Ordinal));
    }

    /// <summary>
    /// 文心助手：把问题交给后台浏览器里打开的 wenxin.baidu.com，拿它生成的正文。
    /// 它是独立网页，看不到我们的对话 —— 所以问题要自带背景。
    /// 撞上「百度安全验证」时如实说明：这不是程序坏了，是百度按 IP 计的匿名额度用完了。
    /// </summary>
    private async Task<string> WenxinToolAsync(JsonElement args, CancellationToken ct)
    {
        string q = GetArg(args, "问题") ?? GetArg(args, "输入") ?? GetArg(args, "q") ?? "";
        if (string.IsNullOrWhiteSpace(q))
            return "参数错误：缺少「问题」。把要问文心的完整内容（含背景）写进去。";

        var bridge = Wenxin;
        if (bridge == null)
            return "文心通道不可用：这台机器上没找到 Edge / Chrome，或者外壳没有初始化它。";

        string? err = null;
        string? reply = await bridge.AskAsync(q, null, ct, e => err = e).ConfigureAwait(false);
        if (reply == null)
        {
            string why = err ?? "未知原因";
            if (why.Contains("安全验证", StringComparison.Ordinal))
                return "文心被「百度安全验证」拦住了：百度按 IP 计的匿名额度用完了，这不是程序出错。\n" +
                       "办法：让用户点界面上的「打开浏览器处理」，在弹出的浏览器里过一次滑块（或扫码登录）就能继续；" +
                       "登录一次之后一般能长期用。也可以改用「网络搜索」拿公开信息。";
            return "文心没答上来：" + why;
        }
        return Truncate("文心助手的回答：\n" + reply, MaxToolOutput);
    }

    private async Task<string> LocalAiToolAsync(JsonElement args, CancellationToken ct)
    {
        string q = GetArg(args, "问题") ?? GetArg(args, "question") ?? GetArg(args, "prompt") ?? "";
        if (string.IsNullOrWhiteSpace(q))
            return "参数错误：缺少「问题」。把要问本机 AI 的完整内容（含背景）写进去。";

        string? wanted = GetArg(args, "程序") ?? GetArg(args, "name") ?? GetArg(args, "agent");
        string? workDir = GetArg(args, "工作目录") ?? GetArg(args, "workDir");

        var pool = LocalAgents.Where(c => c.Enabled).ToList();
        if (pool.Count == 0)
            return "没有可用的本机 AI 程序：去设置 → 本机 AI 里把豆包 CLI / Claude Code / 自写脚本加进来，填好可执行程序路径。";

        LocalAgentCfg chosen;
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            chosen = pool.FirstOrDefault(c =>
                string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Id, wanted, StringComparison.OrdinalIgnoreCase))!;
            if (chosen == null)
                return $"没找到叫「{wanted}」的本机 AI。已配置的有：" + string.Join("、", pool.Select(c => c.Name)) + "。";
        }
        else chosen = pool[0];

        if (!string.IsNullOrWhiteSpace(workDir))
        {
            // 只在本次调用临时换工作目录，不改配置里的原对象
            chosen = new LocalAgentCfg
            {
                Id = chosen.Id, Name = chosen.Name, Command = chosen.Command, Args = chosen.Args,
                WorkDir = workDir, TimeoutSec = chosen.TimeoutSec, UseShell = chosen.UseShell,
                Enabled = chosen.Enabled, Hint = chosen.Hint,
            };
        }

        var (ok, reply, err) = await LocalAiBridge.AskAsync(chosen, q, ct).ConfigureAwait(false);
        if (!ok) return "本机 AI（" + chosen.Name + "）没答上来：" + err;
        return Truncate($"本机 AI「{chosen.Name}」的回答：\n" + reply, MaxToolOutput);
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + $"\n…（已截断，共 {s.Length} 字符）";
}

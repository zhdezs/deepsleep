using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace TrollWrangler;

/// <summary>
/// 混合 Agent：把「对话 / 看图 / 画图 / 生视频 / 听音频 / 看视频」六件事配在同一份档案里。
///
/// 关键点是**共用同一个会话历史**：它不是一个新引擎，而是给现有 Agent 换一套模型绑定，
/// 所以主模型说的话、看图得到的描述、生图用的提示词，本来就是同一条对话里的上下文。
/// </summary>
public sealed class HybridAgent
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>网关根地址（OpenAI 兼容）。填 <c>https://host/v1</c> 或整条 chat 地址都能认。</summary>
    public string ApiUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string ApiFormat { get; set; } = "openai";

    /// <summary>主模型：负责对话 + 默认的看图（能看图的模型直接内联图片）。</summary>
    public string ChatModel { get; set; } = "";
    /// <summary>图片识别专用模型。留空 = 用主模型看（主模型支持视觉时最省一次调用）。</summary>
    public string VisionModel { get; set; } = "";
    /// <summary>图片生成模型。</summary>
    public string ImageModel { get; set; } = "";
    /// <summary>视频生成模型。留空 = 这个混合 Agent 不支持生视频。</summary>
    public string VideoModel { get; set; } = "";
    /// <summary>音频识别模型（chat/completions 的 input_audio）。留空 = 不支持听音频。</summary>
    public string AudioModel { get; set; } = "";
    /// <summary>视频识别模型。留空 = 走「抽帧 + 看图模型」兜底。</summary>
    public string VideoUnderstandModel { get; set; } = "";

    // ---- 槽位级「高级选项」----------------------------------------------
    // 一个槽位可以指向完全不同的服务（别家的地址 + 别家的 Key），留空就沿用 Agent 级的。
    // 有了它，模型配置就全在这一个页面里，不用再跑到「模型 / 图像 / 视频」页各配一遍。

    /// <summary>单个槽位的独立接口。</summary>
    public sealed class HybridSlotApi
    {
        public string Url { get; set; } = "";
        public string Key { get; set; } = "";
        /// <summary>协议：只有对话类槽位有意义（引擎只有一套协议设置）。</summary>
        public string Format { get; set; } = "";

        [JsonIgnore] public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
        [JsonIgnore] public bool HasKey => !string.IsNullOrWhiteSpace(Key);
        [JsonIgnore] public bool Any => HasUrl || HasKey || !string.IsNullOrWhiteSpace(Format);
        /// <summary>界面上的「清空这个槽位的独立接口」：只在保存请求里出现，不落盘。</summary>
        [JsonIgnore] public bool Clear { get; set; }
    }

    public HybridSlotApi ChatAdv { get; set; } = new();
    public HybridSlotApi VisionAdv { get; set; } = new();
    public HybridSlotApi ImageAdv { get; set; } = new();
    public HybridSlotApi VideoAdv { get; set; } = new();
    public HybridSlotApi AudioAdv { get; set; } = new();
    public HybridSlotApi VideoUnderstandAdv { get; set; } = new();

    /// <summary>按槽位键（chatModel / visionModel …）取它的高级选项。</summary>
    public HybridSlotApi AdvOf(string slotKey) => slotKey switch
    {
        "visionModel" => VisionAdv,
        "imageModel" => ImageAdv,
        "videoModel" => VideoAdv,
        "audioModel" => AudioAdv,
        "videoUnderstandModel" => VideoUnderstandAdv,
        _ => ChatAdv,
    };

    /// <summary>有几个槽位用了独立接口（界面上显示「N 个独立接口」）。</summary>
    [JsonIgnore]
    public int AdvCount => new[] { ChatAdv, VisionAdv, ImageAdv, VideoAdv, AudioAdv, VideoUnderstandAdv }
        .Count(a => a != null && a.Any);


    /// <summary>内置的「默认」Agent（走官方网关）：不允许删除，Key 是服务器签发的令牌。</summary>
    public bool BuiltIn { get; set; }

    public string Updated { get; set; } = "";

    /// <summary>用户手填的混合 Agent 至少要有地址和主模型才算配好。</summary>
    [JsonIgnore]
    public bool Configured => ChatModel.Trim().Length > 0 && (BuiltIn || ApiUrl.Trim().Length > 0);

    /// <summary>六个槽位里有几个填了（界面上的「4/6」）。</summary>
    [JsonIgnore]
    public int SlotCount => new[] { ChatModel, VisionModel, ImageModel, VideoModel, AudioModel, VideoUnderstandModel }
        .Count(s => !string.IsNullOrWhiteSpace(s));

    // ---- 地址推导 -------------------------------------------------------
    // 用户可能填 https://host/v1，也可能把整条 .../chat/completions 粘进来；
    // 不统一成根地址，生图那条就会拼成 /chat/completions/images/generations。

    private const string TailChat = "/chat/completions";
    private const string TailImage = "/images/generations";
    private const string TailVideo = "/videos/generations";

    // 给 AppConfig.WithHybrid 拼槽位地址用（外部只需要「拼哪条尾巴」，不需要知道内部实现）
    public const string TailChatOf = TailChat;
    public const string TailImageOf = TailImage;
    public const string TailVideoOf = TailVideo;

    /// <summary>去掉已带的接口尾巴，得到网关根地址。</summary>
    public static string RootOf(string? url)
    {
        string u = (url ?? "").Trim().TrimEnd('/');
        foreach (string tail in new[] { TailChat, TailImage, TailVideo })
        {
            if (u.EndsWith(tail, StringComparison.OrdinalIgnoreCase))
            {
                u = u[..^tail.Length].TrimEnd('/');
                break;
            }
        }
        return u;
    }

    [JsonIgnore] public string ChatUrl => Join(TailChat);
    [JsonIgnore] public string ImageUrl => Join(TailImage);
    [JsonIgnore] public string VideoUrl => Join(TailVideo);
    /// <summary>音频识别走的是对话接口（input_audio 是消息内容的一种）。</summary>
    [JsonIgnore] public string AudioUrl => ChatUrl;

    private string Join(string tail)
    {
        string root = RootOf(ApiUrl);
        return root.Length == 0 ? "" : root + tail;
    }

    /// <summary>把「地址 + 接口尾巴」拼起来；已经带了完整尾巴就原样返回（火山那类 …/tasks 也认）。</summary>
    public static string SlotUrl(string? raw, string tail)
    {
        string u = (raw ?? "").Trim();
        if (u.Length == 0) return "";
        string lower = u.TrimEnd('/').ToLowerInvariant();
        if (lower.EndsWith(TailChat) || lower.EndsWith(TailImage) || lower.EndsWith(TailVideo) ||
            lower.EndsWith("/tasks") || lower.EndsWith("/generations"))
            return u.TrimEnd('/');
        return RootOf(u) + tail;
    }

    /// <summary>槽位的实际地址：填了独立地址就用它，否则用 Agent 的。</summary>
    public string UrlOf(HybridSlotApi? adv, string tail) =>
        adv != null && adv.HasUrl ? SlotUrl(adv.Url, tail) : Join(tail);

    /// <summary>槽位的实际 Key：填了独立的就用独立的。</summary>
    public string KeyOf(HybridSlotApi? adv) =>
        adv != null && adv.HasKey ? adv.Key.Trim() : (ApiKey ?? "").Trim();

    public HybridAgent Clone() => new()
    {
        Id = Id, Name = Name, ApiUrl = ApiUrl, ApiKey = ApiKey, ApiFormat = ApiFormat,
        ChatModel = ChatModel, VisionModel = VisionModel, ImageModel = ImageModel,
        VideoModel = VideoModel, AudioModel = AudioModel, VideoUnderstandModel = VideoUnderstandModel,
        BuiltIn = BuiltIn, Updated = Updated,
        ChatAdv = CopyAdv(ChatAdv), VisionAdv = CopyAdv(VisionAdv), ImageAdv = CopyAdv(ImageAdv),
        VideoAdv = CopyAdv(VideoAdv), AudioAdv = CopyAdv(AudioAdv), VideoUnderstandAdv = CopyAdv(VideoUnderstandAdv),
    };

    private static HybridSlotApi CopyAdv(HybridSlotApi? a) => new()
    {
        Url = a?.Url ?? "", Key = a?.Key ?? "", Format = a?.Format ?? "",
    };

    /// <summary>落盘用：不含令牌（内置 Agent 的 Key 存在 GatewayToken 里，不进这个列表）。</summary>
    public HybridAgent WithoutSecret()
    {
        var c = Clone();
        c.ApiKey = "";
        foreach (var a in new[] { c.ChatAdv, c.VisionAdv, c.ImageAdv, c.VideoAdv, c.AudioAdv, c.VideoUnderstandAdv })
            a.Key = "";
        return c;
    }
}

/// <summary>内置的默认混合 Agent 与官方网关地址。</summary>
public static class HybridDefaults
{
    /// <summary>官方网关根地址（客户端只拿到这里，上游 Key 全在服务器上）。
    /// 注意 /ai 是 nginx 反代前缀，转过之后才是网关自己的 /v1、/auth/*。</summary>
    public const string GatewayRootUrl = "https://deepsleep.liziserver.site/ai";
    public const string GatewayBase = GatewayRootUrl + "/v1";

    public const string DefaultId = "deepsleep-default";

    /// <summary>各槽位用的模型（改这里就等于改所有新装用户的默认）。</summary>
    public const string MainModel = "gpt-6.2-sol";
    public const string MediaModel = "gemini-2.5-flash";
    public const string ImageModel = "gpt-image-2.6";

    /// <summary>构造内置「默认」Agent；token 是服务器按微信账号签发的访问令牌，可为空（未绑定时）。</summary>
    public static HybridAgent Default(string? token) => new()
    {
        Id = DefaultId,
        Name = "默认",
        BuiltIn = true,
        ApiUrl = GatewayBase,
        ApiKey = token ?? "",
        ApiFormat = "openai",
        ChatModel = MainModel,
        VisionModel = MainModel,          // 主模型自己能看图，省一次转发
        ImageModel = ImageModel,
        VideoModel = "",                  // 官方网关没有视频生成
        AudioModel = MediaModel,
        VideoUnderstandModel = MediaModel,
    };

    /// <summary>是不是内置那条（按 id 判断，避免用户改名后认不出来）。</summary>
    public static bool IsDefaultId(string? id)
        => string.Equals((id ?? "").Trim(), DefaultId, StringComparison.OrdinalIgnoreCase);
}

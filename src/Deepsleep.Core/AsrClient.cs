using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>
/// 语音识别（ASR）：把一段录音转成文字。两种协议，按地址区分：
///
/// <c>…/v1/tools/asr</c> —— DeepSeek 的识别接口（账号登录或 API Key 都能用）。
///   multipart 的 <c>file</c> 字段；只吃 16bit PCM WAV 或 Ogg Opus，单个 ≤8MiB、时长 ≤120 秒；
///   返回 <c>{request_id, text, duration_ms}</c>。
///
/// 其它地址 —— OpenAI 兼容的 <c>/audio/transcriptions</c>：多带一个 <c>model</c> 字段，返回 <c>{text}</c>。
///
/// 界面录的音是浏览器给的 16bit PCM（前端自己封的 WAV），正好是 DeepSeek 要的格式，
/// 所以整条链路不需要 ffmpeg，装完就能用。
/// </summary>
public sealed class AsrClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public string Url { get; set; } = "https://api.deepseek.com/v1/tools/asr";
    /// <summary>API Key；<c>dsh:</c> = 用 DeepSeek 账号登录的 token。</summary>
    public string ApiKey { get; set; } = "";
    /// <summary>只有 OpenAI 兼容那类接口要模型名；DeepSeek 的 /tools/asr 不认这个字段。</summary>
    public string Model { get; set; } = "";
    public string Language { get; set; } = "zh";
    public string LastError { get; private set; } = "";
    /// <summary>上一次识别出来的时长（毫秒），界面用来显示「说了多久」。</summary>
    public int LastDurationMs { get; private set; }

    public bool Configured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Url);

    private bool DeepSeek => (Url ?? "").Contains("/tools/asr", StringComparison.OrdinalIgnoreCase)
                             || (Url ?? "").Contains("api.deepseek.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>识别一个本地音频文件；失败返回 null，原因在 LastError。</summary>
    public async Task<string?> TranscribeAsync(string path, CancellationToken ct = default)
    {
        LastError = "";
        LastDurationMs = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { LastError = "音频文件不存在"; return null; }
        if (!Configured) { LastError = "没有配置语音识别（设置 → 混合 Agent → 语音识别，或登录 DeepSeek 账号）"; return null; }

        var fi = new FileInfo(path);
        if (fi.Length > 8L * 1024 * 1024) { LastError = "录音太大（DeepSeek 单个上限 8MB）"; return null; }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(90));

            using var form = new MultipartFormDataContent();
            byte[] bytes = await File.ReadAllBytesAsync(path, cts.Token).ConfigureAwait(false);
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue(MediaTypeOf(path));
            form.Add(file, "file", Path.GetFileName(path));
            if (!DeepSeek)
            {
                form.Add(new StringContent(string.IsNullOrWhiteSpace(Model) ? "whisper-1" : Model.Trim()), "model");
                if (!string.IsNullOrWhiteSpace(Language)) form.Add(new StringContent(Language), "language");
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, Url.Trim()) { Content = form };
            ApplyAuth(req, ApiKey.Trim());

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token)
                .ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                LastError = DescribeStatus((int)resp.StatusCode) + (body.Length > 0 ? " " + Clip(body) : "");
                return null;
            }

            return ParseText(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { LastError = "已取消"; return null; }
        catch (OperationCanceledException) { LastError = "语音识别超时（90 秒）"; return null; }
        catch (Exception ex) { LastError = ex.GetBaseException().Message; return null; }
    }

    /// <summary>解析返回体：DeepSeek 是 {text,duration_ms}，OpenAI 兼容是 {text}，也可能套一层 data。</summary>
    private string? ParseText(string body)
    {
        try
        {
            using var d = JsonDocument.Parse(body);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { LastError = "返回格式不认识"; return null; }

            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                root = data;

            // 平台的信封：{code:0, data:{biz_code, biz_data}}
            if (root.TryGetProperty("biz_data", out var biz) && biz.ValueKind == JsonValueKind.Object)
                root = biz;

            if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String &&
                !root.TryGetProperty("text", out _))
            {
                LastError = "识别失败：" + Clip(msg.GetString() ?? "");
                return null;
            }

            if (root.TryGetProperty("duration_ms", out var dm) && dm.ValueKind == JsonValueKind.Number)
                LastDurationMs = dm.GetInt32();

            if (root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
            {
                string text = (t.GetString() ?? "").Trim();
                if (text.Length == 0) { LastError = "没听清（识别结果为空）"; return null; }
                return text;
            }

            LastError = "返回里没有 text 字段";
            return null;
        }
        catch (JsonException)
        {
            LastError = "返回不是 JSON：" + Clip(body);
            return null;
        }
    }

    private static string MediaTypeOf(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" => "audio/wav",
            ".ogg" or ".opus" => "audio/ogg",
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            ".webm" => "audio/webm",
            _ => "application/octet-stream",
        };

    private static string Clip(string s) => s.Length > 200 ? s[..200] : s;

    private static string DescribeStatus(int code) => code switch
    {
        401 => "鉴权失败（DeepSeek 账号登录可能过期，或 Key 不对）",
        402 => "额度不足（账号余额 / 赠送额度用完了）",
        400 or 413 => "录音被拒（格式不对、太长或超过 8MB）",
        404 => "这个地址没有识别接口（检查 URL）",
        408 or 504 => "服务端超时",
        429 or 503 => "限流，稍后重试",
        _ => $"HTTP {code}",
    };

    private static void ApplyAuth(HttpRequestMessage req, string key)
    {
        if (ApiClient.IsDshKey(key))
        {
            string token = key.Length > ApiClient.DshKey.Length
                ? key[ApiClient.DshKey.Length..]
                : (ApiClient.DshToken?.Invoke() ?? "");
            if (token.Trim().Length == 0) throw new InvalidOperationException("DeepSeek 账号没有登录");
            DeepSeekAccount.ApplyAccountHeaders(req, token.Trim());
            return;
        }
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}

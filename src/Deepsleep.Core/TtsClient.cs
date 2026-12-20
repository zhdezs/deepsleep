using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>
/// 语音生成（TTS）。两种协议，按地址区分：
///
/// <c>…/v1/tools/tts</c> —— DeepSeek 的语音合成（账号登录或 API Key 都能用）。
///   请求体 <c>{text, voice_id, format:"pcm", filter_markdown:false}</c>；返回 24kHz / 16bit / 单声道裸 PCM 流。
///   裸 PCM 没头没长度，浏览器和播放器都放不了，所以这里自己补一个 44 字节的 WAV 头再落盘。
///
/// 其它地址 —— OpenAI 兼容的 <c>/audio/speech</c>（如 SiliconFlow / 自建网关）：
///   <c>{model, input, voice, response_format:"mp3"}</c>，直接返回音频字节。
///
/// 这一层只负责「把文本变成能播的音频文件」，不碰模型编排。
/// </summary>
public sealed class TtsClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public string Url { get; set; } = "https://api.deepseek.com/v1/tools/tts";
    /// <summary>API Key；<c>dsh:</c> = 用 DeepSeek 账号登录的 token。</summary>
    public string ApiKey { get; set; } = "";
    /// <summary>DeepSeek：音色 id（stella 女声 / tide 男声）；OpenAI 兼容：模型名或音色名。</summary>
    public string Model { get; set; } = "stella";
    public string SaveDir { get; set; } = "";
    public string LastError { get; private set; } = "";

    public bool Configured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Url);

    /// <summary>生成语音并返回本地音频路径；失败返回 null，原因在 LastError。</summary>
    /// <param name="saveDir">可选：这次落在哪个目录（流式朗读按会话/轮次分文件夹）。</param>
    public async Task<string?> SpeakAsync(string text, string? voice, CancellationToken ct = default, string? saveDir = null)
    {
        LastError = "";
        text = (text ?? "").Trim();
        if (text.Length == 0) { LastError = "文本为空"; return null; }
        if (!Configured) { LastError = "没有配置语音生成（去设置 → 混合 Agent → 语音生成）"; return null; }

        string url = Url.Trim();
        bool deepseek = url.Contains("/tools/tts", StringComparison.OrdinalIgnoreCase)
                        || url.Contains("api.deepseek.com", StringComparison.OrdinalIgnoreCase);
        string used = string.IsNullOrWhiteSpace(voice) ? (string.IsNullOrWhiteSpace(Model) ? "stella" : Model.Trim()) : voice.Trim();

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(120));

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            object payload = deepseek
                ? new { text, voice_id = used, format = "pcm", filter_markdown = false }
                : new { model = string.IsNullOrWhiteSpace(Model) ? "tts-1" : Model.Trim(), input = text, voice = used, response_format = "mp3" };
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            ApplyAuth(req, ApiKey.Trim());

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string body = "";
                try { body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false); } catch { }
                if (body.Length > 200) body = body[..200];
                LastError = DescribeStatus((int)resp.StatusCode) + (body.Length > 0 ? " " + body : "");
                return null;
            }

            // 200 但返回 JSON = 服务端在正文里报错（DeepSeek 的约定），不能当音频写进文件
            string ctype = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (ctype.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                LastError = "语音合成失败：" + (body.Length > 200 ? body[..200] : body);
                return null;
            }

            byte[] audio;
            using (var ms = new MemoryStream())
            {
                using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                byte[] buf = new byte[64 * 1024];
                int n;
                while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                    ms.Write(buf, 0, n);
                audio = ms.ToArray();
            }
            if (audio.Length == 0) { LastError = "服务端没有返回音频"; return null; }

            string dir = !string.IsNullOrWhiteSpace(saveDir) ? saveDir!
                       : string.IsNullOrWhiteSpace(SaveDir) ? Path.GetTempPath() : SaveDir;
            Directory.CreateDirectory(dir);
            // DeepSeek 那个接口回的是裸 PCM。但如果哪天它改成直接回 WAV（或者中间过了层网关），
            // 再补一个头就会变成「RIFF 套 RIFF」—— 播放器只认第一个头，音频时长按数据块算，
            // 结果是一句话只放出开头一小截。所以先看魔数，已经是 WAV 就原样落盘。
            bool alreadyWav = IsRiffWav(audio);
            string ext = alreadyWav ? ".wav" : (deepseek ? ".wav" : Mp3OrWav(ctype));
            // 毫秒进文件名：流式朗读一句话一个文件，秒级时间戳会互相覆盖
            string path = Path.Combine(dir, "tts-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ext);
            File.WriteAllBytes(path, alreadyWav ? audio : (deepseek ? Wav(audio) : audio));
            return path;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LastError = "已取消";
            return null;
        }
        catch (OperationCanceledException)
        {
            LastError = "语音合成超时（120 秒）";
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.GetBaseException().Message;
            return null;
        }
    }

    private static string Mp3OrWav(string ctype)
        => ctype.Contains("wav", StringComparison.OrdinalIgnoreCase) ? ".wav"
         : ctype.Contains("mpeg", StringComparison.OrdinalIgnoreCase) || ctype.Contains("mp3", StringComparison.OrdinalIgnoreCase) ? ".mp3"
         : ".mp3";

    private static string DescribeStatus(int code) => code switch
    {
        401 => "鉴权失败（DeepSeek 账号登录可能过期，或 Key 不对）",
        402 => "额度不足（账号余额 / 赠送额度用完了）",
        400 or 413 => "文本被拒（太长或含不允许的内容）",
        404 => "这个地址没有语音接口（检查 URL）",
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

    /// <summary>已经是一个 WAV（或 RIFF 容器）就别再补头了。</summary>
    private static bool IsRiffWav(byte[] audio)
        => audio.Length >= 12 &&
           audio[0] == (byte)'R' && audio[1] == (byte)'I' && audio[2] == (byte)'F' && audio[3] == (byte)'F' &&
           audio[8] == (byte)'W' && audio[9] == (byte)'A' && audio[10] == (byte)'V' && audio[11] == (byte)'E';

    /// <summary>给裸 PCM 补 WAV 头：24kHz、16bit、单声道（DeepSeek 语音接口的格式）。</summary>
    private static byte[] Wav(byte[] pcm)
    {
        const int rate = 24000, channels = 1, bits = 16;
        int dataLen = pcm.Length;
        using var ms = new MemoryStream(44 + dataLen);
        using var w = new BinaryWriter(ms, Encoding.ASCII, true);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataLen);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);                       // fmt 块长度
        w.Write((short)1);                 // PCM
        w.Write((short)channels);
        w.Write(rate);
        w.Write(rate * channels * bits / 8);   // 字节率
        w.Write((short)(channels * bits / 8)); // 块对齐
        w.Write((short)bits);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataLen);
        w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>
/// DeepSeek 的全家桶工具接口：搜索 / 抓取 / 语音识别 / 语音合成。
///
/// 这一层只放「登录账号之后该优先走的那几条」。它们和 <c>/anthropic/v1/messages</c> 用同一个
/// <c>x-dsh-auth-token</c>，所以只要账号登录着就能直接调，不用再配一轮 Key。
///
/// 搜索 / 抓取接在 <see cref="WebCrawler"/> 前面：有账号就走结构化结果（快、干净、没有验证码），
/// 失败或没登录再落回内置爬虫 —— 两条路都在，用户不会因为登了账号反而查不到东西。
/// </summary>
public static class DeepSeekTools
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public const string SearchUrl = "https://api.deepseek.com/v1/tools/search";
    public const string FetchUrl = "https://api.deepseek.com/v1/tools/fetch";

    /// <summary>账号 token（由 Kernel 挂上来）。空 = 没登录，这层整体不工作。</summary>
    public static Func<string?>? Token { get; set; }

    private static bool Ready => (Token?.Invoke() ?? "").Trim().Length > 0;

    /// <summary>搜索：返回标题 / 链接 / 摘要。失败返回空表（调用方自己回落）。</summary>
    public static async Task<List<SearchHit>> SearchAsync(string query, int count, CancellationToken ct)
    {
        if (!Ready) return new List<SearchHit>();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            var payload = new { query, count = Math.Clamp(count, 1, 20), need_content = false };
            using var req = new HttpRequestMessage(HttpMethod.Post, SearchUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            DeepSeekAccount.ApplyAccountHeaders(req, Token!.Invoke()!.Trim());

            using var resp = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new List<SearchHit>();

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) root = data;

            if (!root.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return new List<SearchHit>();

            var hits = new List<SearchHit>();
            foreach (var r in arr.EnumerateArray())
            {
                string title = Str(r, "title");
                string url = Str(r, "url");
                if (url.Length == 0) continue;
                string snip = Str(r, "snippet");
                if (snip.Length == 0) snip = Str(r, "summary");
                if (snip.Length == 0) snip = Str(r, "content");
                if (snip.Length > 400) snip = snip[..400];
                string site = Str(r, "site_name");
                hits.Add(new SearchHit
                {
                    Title = title.Length > 0 ? title : url,
                    Url = url,
                    Snippet = snip,
                    Engine = site.Length > 0 ? "DeepSeek·" + site : "DeepSeek",
                });
                if (hits.Count >= count) break;
            }
            return hits;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new List<SearchHit>();
        }
        catch
        {
            return new List<SearchHit>();
        }
    }

    /// <summary>抓取：返回正文；失败返回 null（调用方回落到本地抓取）。</summary>
    public static async Task<string?> FetchAsync(string url, CancellationToken ct, int maxChars = 8000)
    {
        if (!Ready) return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            using var req = new HttpRequestMessage(HttpMethod.Post, FetchUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { url }), Encoding.UTF8, "application/json"),
            };
            DeepSeekAccount.ApplyAccountHeaders(req, Token!.Invoke()!.Trim());

            using var resp = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) root = data;

            string text = Str(root, "content");
            if (text.Length == 0) return null;
            if (text.Length > maxChars) text = text[..maxChars] + "\n…（已截断）";
            string title = Str(root, "title");
            return title.Length > 0 ? "标题：" + title + "\n\n" + text : text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim()
            : "";
}

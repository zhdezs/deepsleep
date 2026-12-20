using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

using TrollWrangler;

/// <summary>
/// 设置页「关联豆包」相关命令：
///   doubaoInfo   —— 检测本机豆包客户端（路径/版本/是否运行）
///   doubaoModels —— 从豆包本体缓存里拉出它在用的模型清单，灌进 DeepSleep 的模型下拉
///   doubaoOpen   —— 打开本机豆包客户端（没装就开官网）
/// </summary>
public sealed partial class Kernel
{
    private object DoubaoJson()
    {
        var d = DoubaoLink.Detect();
        return new
        {
            installed = d.Installed,
            path = d.Path,
            version = d.Version,
            running = d.Running,
            site = DoubaoLink.Site,
            arkUrl = DoubaoLink.ArkChatUrl,
        };
    }

    private void EmitDoubaoInfo() => Emit(new { ev = "doubaoInfo", info = DoubaoJson() });

    /// <summary>打开本机豆包；没装就开官网。</summary>
    private void OpenDoubao()
    {
        var d = DoubaoLink.Detect();
        string target = d.Installed ? d.Path : DoubaoLink.Site;
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            Toast(d.Installed ? "已打开本机豆包客户端。" : "本机没检测到豆包，已打开官网，安装后再连。", "info");
        }
        catch (Exception ex)
        {
            Toast("打开失败：" + ex.Message + "。你也可以手动访问 " + DoubaoLink.Site, "error");
        }
    }

    /// <summary>
    /// 从豆包本体拉模型清单。做成两步都自动：
    /// 1) 从豆包缓存提取模型；2) 把「绑定平台」的方舟地址/协议预填好（不动 Key），
    /// 再把清单按 apiModels 的格式推给前端，模型下拉立即可选。
    /// 用户仍需在设置里补方舟 API Key 才能真正调用（这一步组件本体不提供）。
    /// </summary>
    private void DoubaoModels(JsonElement a)
    {
        bool force = GetBool(a, "force");
        var result = DoubaoLink.FetchModels(cached: !force);
        var list = result.Models;

        // 缓存里一个模型都没提到（豆包从没跑过/缓存被清）→ 用官方常用模型兜底，
        // 保证「拉模型」按钮永远能给出一份可用的清单，而不是空白。
        if (list.Count == 0)
        {
            list = FallbackDoubaoModels();
        }

        var models = list.Select(m => new { id = m.Id, label = m.Label, free = false, kind = m.Kind }).ToList();

        // 把方舟地址/协议预填进当前配置；Key 保留用户原来的（可能已绑过方舟），不覆盖。
        bool cfgChanged = false;
        if (!string.Equals(_config.ApiUrl, DoubaoLink.ArkChatUrl, StringComparison.OrdinalIgnoreCase))
        {
            _config.ApiUrl = DoubaoLink.ArkChatUrl;
            cfgChanged = true;
        }
        if (!string.Equals(_config.ApiFormat, "openai", StringComparison.OrdinalIgnoreCase))
        {
            _config.ApiFormat = "openai";
            cfgChanged = true;
        }
        if (cfgChanged)
        {
            _config.Save();
            _engine.ApplyConfig(EffectiveCfg);
            _agent.ApplyConfig(EffectiveCfg);
            _clusterAgent.ApplyConfig(EffectiveCfg);
        }

        // 写进模型缓存（按方舟地址+openai 为 key），这样重启/打开设置还能拿到这份列表
        SaveModelCache(DoubaoLink.ArkChatUrl, "openai",
            list.Select(m => new ModelEntry { Id = m.Id, Label = m.Label, Free = false }).ToList());

        Emit(new
        {
            ev = "doubaoModels",
            ok = list.Count > 0,
            count = list.Count,
            source = result.Source,
            filesScanned = result.FilesScanned,
            models = models,
            arkUrl = DoubaoLink.ArkChatUrl,
            hasKey = !string.IsNullOrWhiteSpace(_config.ApiKey),
        });
        Emit(new
        {
            ev = "apiModels",
            ok = list.Count > 0,
            error = list.Count == 0 ? "豆包本体缓存里没找到模型。" : "",
            count = list.Count,
            freeCount = 0,
            autoModel = "",
            autoSelected = false,
            changed = true,
            cached = true,
            fetchedUtc = DateTime.UtcNow.ToString("o"),
            models = models,
        });
        if (cfgChanged) EmitSettings();
    }

    /// <summary>豆包本体缓存缺失时的兜底清单：火山方舟当前主推的模型 ID。</summary>
    private static List<DoubaoLink.ModelItem> FallbackDoubaoModels()
    {
        string[] ids =
        {
            "doubao-seed-2-1-pro", "doubao-seed-2-1-lite", "doubao-seed-2-1-turbo",
            "doubao-seed-2-0-pro", "doubao-seed-2-0-lite", "doubao-seed-2-0-mini",
            "doubao-seed-2-0-pro-260215", "doubao-seed-2-0-lite-260428LTS",
            "deepseek-v4-1-flash", "deepseek-v4-pro", "glm-5-4", "kimi-k3-1-pro",
        };
        return ids.Select(id => new DoubaoLink.ModelItem
        {
            Id = id,
            Label = char.ToUpperInvariant(id[0]) + id.Substring(1),
            Kind = "chat",
        }).ToList();
    }
}

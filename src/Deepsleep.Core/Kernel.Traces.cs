using System;
using System.Text.Json;
using TrollWrangler;

namespace TrollWrangler.Core;

/// <summary>
/// 运行轨迹面板的后端：只读 data/traces/&lt;日期&gt;.jsonl。
///
/// 之前轨迹只写不读 —— 文件在磁盘上，界面里没有任何入口，用户自然「没看到」。
/// 这里把「有哪几天 / 当天哪些步」交出去，界面按时间倒序显示，支持按会话、类型、只看失败。
/// </summary>
public sealed partial class Kernel
{
    private void EmitTraces(JsonElement a)
    {
        string date = (GetStr(a, "date") ?? "").Trim();
        int sid = GetInt(a, "sid", 0);
        string kind = (GetStr(a, "kind") ?? "").Trim();
        bool failed = GetBool(a, "failed");
        int limit = GetInt(a, "limit", 300);

        var rows = _traces?.Read(date, sid, kind, failed, limit) ?? new();
        Emit(new
        {
            ev = "traces",
            date = date.Length > 0 ? date : DateTime.Now.ToString("yyyy-MM-dd"),
            days = _traces?.Dates() ?? new(),
            dir = _traces?.Dir ?? "",
            sid,
            kind,
            failed,
            count = rows.Count,
            rows,
        });
    }

    private void OpenTraceDir()
    {
        string dir = _traces?.Dir ?? "";
        if (dir.Length == 0) return;
        try { OpenPath(dir); } catch (Exception ex) { Toast("打开轨迹目录失败：" + ex.Message, "error"); }
    }
}

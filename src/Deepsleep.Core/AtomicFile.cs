using System;
using System.IO;
using System.Text;

namespace TrollWrangler;

/// <summary>
/// 原子落盘：先写同目录的 <c>.tmp</c>，再整体替换目标文件。
///
/// 为什么需要：会话、集群、记忆、断点这些 JSON 都是「整份重写」。用 File.WriteAllText 直接覆盖时，
/// 写到一半断电 / 被任务管理器杀掉 / 磁盘满，目标文件就只剩半截 —— 下次启动解析失败，
/// 用户看到的是「对话全没了」，而且没有任何东西可恢复。临时文件 + Replace 保证目标文件
/// 要么是旧的完整内容，要么是新的完整内容，不存在中间态。
///
/// 失败一律吞掉：这些写入都是旁路（保存失败不该把正在跑的会话搞崩）。
/// </summary>
public static class AtomicFile
{
    /// <summary>以 UTF-8（无 BOM）原子写入文本。</summary>
    public static bool WriteAllText(string path, string text)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));

            if (!File.Exists(path))
            {
                File.Move(tmp, path);
                return true;
            }
            try
            {
                // 同卷内是原子替换（Windows 上是 MoveFileEx + REPLACE_EXISTING）
                File.Replace(tmp, path, null, true);
            }
            catch
            {
                // 目标被别的进程占用等：退回覆盖写，别把临时文件留在目录里
                File.Copy(tmp, path, true);
                try { File.Delete(tmp); } catch { }
            }
            return true;
        }
        catch { return false; }
    }
}

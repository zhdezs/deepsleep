using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TrollWrangler;

namespace TrollWrangler.Core;

/// <summary>
/// 语音中枢：把「模型输出的文字」和「麦克风进来的声音」串成一个环。
///
/// 三条链路都走这里，配置也只在这里对齐一次：
///   1. 流式朗读 —— 正文边流边按句合成，落盘到 data/voice/&lt;会话&gt;/&lt;轮次&gt;/，气泡上可以直接重播；
///   2. 语音输入 —— 界面录的 16bit PCM 传到内核 → 识别成文字 → 塞回输入框；
///   3. 打电话  —— 录音 → 识别 → 交给 Router 回答（回答照旧边走边合成）→ 播完再录，循环。
///
/// 静音是硬开关：它一开，第 1 条连请求都不发（不花钱），第 2、3 条只做识别不给声音。
/// </summary>
public sealed partial class Kernel
{
    private VoiceStream? _voice;

    /// <summary>
    /// 每个会话「这一轮回答的气泡 id」。
    ///
    /// 为什么要单独记：合成为异步，轮末的最后几句往往在 RunAgentAsync 的 finally
    /// 已经把 _streamItems 清掉之后才合成完 —— 那时按 sid 找不到气泡，音频就变成
    /// 「没有归属」的孤儿（气泡上没有「重播」，重开界面也没了）。这里给它们留一份快照。
    /// </summary>
    private readonly Dictionary<int, string> _voiceLastMsg = new();

    /// <summary>流式朗读引擎（懒建：没配语音就完全不占资源）。</summary>
    private VoiceStream Voice
    {
        get
        {
            if (_voice != null) return _voice;
            _voice = new VoiceStream();
            _voice.PartReady += OnVoicePart;
            SyncVoice();
            return _voice;
        }
    }

    /// <summary>把当前配置灌进朗读引擎。设置 / 混合 Agent 一变就调一次。</summary>
    private void SyncVoice()
    {
        if (_voice == null) return;
        _voice.Tts = _agent.Tts;
        _voice.Muted = _config.VoiceMuted;
        // 通话模式必须出声：就算「流式朗读」被关掉，打电话也得念（否则对面一声不响）
        _voice.Auto = _config.VoiceAuto || _config.VoiceCall;
        _voice.RootDir = Path.Combine(_dataDir, "voice");
        PruneVoiceOnce();
    }

    private bool _prunedVoice;

    /// <summary>
    /// 清理旧语音：一句一个 wav，攒起来很快（一小时对话几十兆）。
    /// 只删 30 天前的文件，并且只在启动后跑一次 —— 别在用户说话的时候去动磁盘。
    /// </summary>
    private void PruneVoiceOnce()
    {
        if (_prunedVoice) return;
        _prunedVoice = true;
        string root = Path.Combine(_dataDir, "voice");
        if (!Directory.Exists(root)) return;
        _ = Task.Run(() =>
        {
            try
            {
                DateTime cutoff = DateTime.Now.AddDays(-30);
                foreach (string f in Directory.EnumerateFiles(root, "*.wav", SearchOption.AllDirectories))
                {
                    try { if (File.GetLastWriteTime(f) < cutoff) File.Delete(f); } catch { }
                }
            }
            catch { }
        });
    }

    /// <summary>一轮答话开始：换轮次目录，清掉上一轮的残余句子。</summary>
    private void VoiceTurnBegin(int sid)
    {
        // 新一轮的气泡还没建：上一轮的 id 快照必须作废，否则这一轮头几句会被挂到上一条回答上。
        lock (_gate) { _voiceLastMsg.Remove(sid); }
        if (!Voice.Ready) return;
        Voice.BeginTurn(sid, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
    }

    /// <summary>一轮答话结束：把最后半句也念掉。</summary>
    private void VoiceTurnEnd(int sid)
    {
        if (_voice == null) return;
        _voice.EndTurn(sid);
    }

    /// <summary>
    /// 轮末收尾：先把这条气泡的 id 存成快照，再让 VoiceStream 把最后半句送去合成。
    /// 调用方（RunAgentAsync 的 finally）必须在本方法**之后**才清 _streamItems。
    /// </summary>
    private void VoiceFinishTurn(int sid, ChatItem? last)
    {
        lock (_gate)
        {
            if (last != null && last.Id.Length > 0) _voiceLastMsg[sid] = last.Id;
            else _voiceLastMsg.Remove(sid);
        }
        VoiceTurnEnd(sid);
    }

    /// <summary>一段音频合成好了：挂到当前这条 AI 气泡上，并推给界面播。</summary>
    private void OnVoicePart(int sid, VoiceStream.Part part)
    {
        string? url = null;
        string id = "";
        lock (_gate)
        {
            // 先找正在流的那条气泡；流完了就按轮末留下的快照找回它的 id，
            // 再从会话里把条目取出来，这样「语音挂到气泡上」和「VoiceParts 落盘」都不会漏。
            ChatItem? item = null;
            if (_streamItems.TryGetValue(sid, out var live)) item = live;
            else if (_voiceLastMsg.TryGetValue(sid, out var lastId) && lastId.Length > 0)
                item = _agentConvs.FirstOrDefault(c => c.Sid == sid)?.Items.FirstOrDefault(x => x.Id == lastId);

            if (item != null)
            {
                id = item.Id;
                if (part.Path.Length > 0)
                {
                    lock (item.VoiceParts)
                    {
                        if (!item.VoiceParts.Contains(part.Path)) item.VoiceParts.Add(part.Path);
                    }
                }
            }
        }
        if (part.Path.Length > 0) url = ImageUrl(part.Path);

        Emit(new
        {
            ev = "voice",
            conv = sid,
            id,
            seq = part.Seq,
            url,
            chars = part.Chars,
            ms = part.Ms,
            err = part.Error,
            text = part.Text,
        });

        // 报错条件要和「什么情况下才会去合成」一致：通话中即使关了流式朗读也在念，
        // 那种时候合成失败同样得让用户知道，否则就是「电话那头突然没声」。
        if (part.Error.Length > 0 && (_config.VoiceAuto || _config.VoiceCall))
            Toast("语音合成失败：" + Clip(part.Error, 120), "error");
        ScheduleSave();
    }

    /// <summary>语音状态推给界面（顶栏喇叭、输入框麦克风、通话面板都用它）。</summary>
    private void EmitVoice()
    {
        var tts = _agent.Tts;
        var asr = _agent.Asr;
        Emit(new
        {
            ev = "voiceState",
            muted = _config.VoiceMuted,
            auto = _config.VoiceAuto,
            call = _config.VoiceCall,
            ttsOk = tts.Configured,
            asrOk = asr.Configured,
            voice = tts.Model,
            url = tts.Url,
            asrUrl = asr.Url,
        });
    }

    /// <summary>顶栏喇叭：静音 / 取消静音。</summary>
    private void VoiceMute(bool muted)
    {
        _config.VoiceMuted = muted;
        _config.Save();
        SyncVoice();
        if (muted) _voice?.Cancel(_agentCur.Sid);
        EmitVoice();
        Toast(muted ? "已静音：不再合成语音（不花额度）。" : "已取消静音：回答会边流边念。", "info");
    }

    /// <summary>流式朗读的总开关（关掉 = 只在整段答完合成一次，或者干脆不合成）。</summary>
    private void SetVoiceAuto(bool auto)
    {
        _config.VoiceAuto = auto;
        _config.Save();
        SyncVoice();
        // 关掉就把正在念的停掉：用户点「关闭」的意图是「现在别念了」，
        // 只改设置不取消的话，这一轮已经排队的句子还会继续念完。
        if (!auto) _voice?.Cancel(_agentCur.Sid);
        EmitVoice();
        Toast(auto ? "已开启流式朗读。" : "已关闭流式朗读。", "info");
    }

    /// <summary>「生成语音」命令：把一段文字直接念出来（界面上的朗读按钮 / 工具共用）。</summary>
    private async Task VoiceSpeakAsync(System.Text.Json.JsonElement a)
    {
        string text = GetStr(a, "text") ?? "";
        if (text.Trim().Length == 0) { Toast("没有要念的文字。", "warn"); return; }
        if (_config.VoiceMuted) { Toast("现在开着静音，先点顶栏喇叭关掉。", "warn"); return; }

        var tts = _agent.Tts;
        if (!tts.Configured) { Toast("还没配语音生成：登录 DeepSeek 账号即可自动接上。", "warn"); return; }

        string dir = Path.Combine(_dataDir, "voice", GetInt(a, "conv", _agentCur.Sid).ToString());
        string? path = await tts.SpeakAsync(text, GetStr(a, "voice"), default, dir).ConfigureAwait(false);
        if (path == null)
        {
            Toast("语音生成失败：" + Clip(tts.LastError, 120), "error");
            return;
        }
        Emit(new { ev = "voiceSay", url = ImageUrl(path), path });
    }

    /// <summary>
    /// 语音输入：界面把录好的 WAV 以 base64 传上来，这里落盘 → 识别 → 把文字回给界面。
    /// 返回的 <c>ev:asr</c> 里带 <c>text</c> 和 <c>ms</c>（说了多久），失败带 <c>error</c>。
    /// </summary>
    private async Task VoiceAsrAsync(System.Text.Json.JsonElement a)
    {
        string b64 = GetStr(a, "audio") ?? "";
        if (b64.Length == 0) { Emit(new { ev = "asr", ok = false, error = "没有收到录音" }); return; }

        var asr = _agent.Asr;
        if (!asr.Configured)
        {
            Emit(new { ev = "asr", ok = false, error = "还没配语音识别：登录 DeepSeek 账号即可自动接上（/v1/tools/asr）。" });
            return;
        }

        string path;
        try
        {
            byte[] bytes = Convert.FromBase64String(b64);
            string dir = Path.Combine(_dataDir, "voice", "mic");
            Directory.CreateDirectory(dir);
            path = Path.Combine(dir, "mic-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".wav");
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Emit(new { ev = "asr", ok = false, error = "录音写入失败：" + ex.Message });
            return;
        }

        string? text = await asr.TranscribeAsync(path).ConfigureAwait(false);
        if (text == null)
        {
            Emit(new { ev = "asr", ok = false, error = string.IsNullOrWhiteSpace(asr.LastError) ? "识别失败" : asr.LastError });
            return;
        }
        Emit(new { ev = "asr", ok = true, text, ms = asr.LastDurationMs, path });
    }

    /// <summary>
    /// 开始通话：内核先切到「必须出声」态。
    /// 以前界面只在自己那边把 inCall 置 true，内核要到第一轮录音传上来才知道在通话 ——
    /// 那之前如果「流式朗读」是关着的，第一句回答就不会合成，用户听到的是沉默。
    /// </summary>
    private void VoiceCallBegin()
    {
        _config.VoiceCall = true;
        SyncVoice();
        EmitVoice();
    }

    /// <summary>
    /// 「打电话」的一轮：录音 → 识别 → 当作用户发言交给 Router。
    /// 回答本身不用管 —— 它照旧走流式朗读，合成好一段推一段，界面播完再录下一轮。
    /// </summary>
    private async Task VoiceCallTurnAsync(System.Text.Json.JsonElement a)
    {
        int sid = GetInt(a, "conv", _agentCur.Sid);
        // 通话态只在内存里（AppConfig.VoiceCall 带 [JsonIgnore]）：这里不写盘，
        // 每轮都 Save 一次既没意义，还会让「通关掉程序」变成下次启动自动朗读。
        _config.VoiceCall = true;
        SyncVoice();

        string b64 = GetStr(a, "audio") ?? "";
        if (b64.Length == 0) { Emit(new { ev = "call", phase = "idle", note = "没有收到录音" }); return; }

        string path;
        try
        {
            byte[] bytes = Convert.FromBase64String(b64);
            string dir = Path.Combine(_dataDir, "voice", "call");
            Directory.CreateDirectory(dir);
            path = Path.Combine(dir, "call-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".wav");
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Emit(new { ev = "call", phase = "idle", note = "录音写入失败：" + ex.Message });
            return;
        }

        string? text = await _agent.Asr.TranscribeAsync(path).ConfigureAwait(false);
        if (text == null)
        {
            Emit(new { ev = "call", phase = "idle", note = _agent.Asr.LastError, silent = true });
            return;
        }
        Emit(new { ev = "call", phase = "heard", text });

        // 交给常规链路：这样上下文、工具、模型都和打字说话完全一样，不另开一套。
        // 答完发一条 answered：界面靠它判断「这一轮说完了」，等语音播干净再开始录音，
        // 否则边听边录会把音箱的声音当成用户说话。
        await SendAsync(0, text, "").ConfigureAwait(false);
        Emit(new { ev = "call", phase = "answered" });
    }

    /// <summary>挂断：退出通话模式，停掉还在合成的句子。</summary>
    private void VoiceCallEnd()
    {
        // 同样只在内存里翻：挂断不等于改设置，没必要写盘。
        _config.VoiceCall = false;
        SyncVoice();
        _voice?.Cancel(_agentCur.Sid);
        EmitVoice();
        Emit(new { ev = "call", phase = "ended" });
    }
}

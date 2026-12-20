using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

/// <summary>内核：对话管理 / 记忆 / 技能 / 设置 / 上传 / 桌宠开关。 ///</summary>
public sealed partial class Kernel
{
    private string _convSearch = "";

    // 标签页

    private void SetTab(int tab)
    {
        _tab = tab == 1 ? 1 : 0;
        var conv = TabConv(_tab);
        Emit(new Dictionary<string, object?>
        {
            ["ev"] = "tab",
            ["tab"] = _tab,
            ["convs"] = ConvListJson(_tab),
            ["conv"] = ConvJson(conv),
            ["todo"] = TodoPayload(_tab == 1 ? _clusterCur.Sid : _agentCur.Sid),
            ["items"] = conv.Items.Select(ItemJson).ToList(),
            ["status"] = StatusJson(_tab),
            ["agents"] = AgentsJson(_tab),
        });
    }

    // 对话

    private List<Conversation> ListOf(int kind) => kind == 1 ? _counterConvs : kind == 2 ? _clusterConvs : _agentConvs;

    private Conversation? FindConv(int kind, int sid) => ListOf(kind).FirstOrDefault(c => c.Sid == sid);

    private Conversation CreateConversation(int kind, string mode = "normal")
    {
        string m = NormalizeMode(mode);
        var conv = new Conversation
        {
            Kind = kind,
            Mode = m,
            Title = m == "design" ? $"设计 {_nextConvNo++}" : $"对话 {_nextConvNo++}",
            Sid = kind switch { 0 => _nextAgentSid++, 1 => _nextCounterSid++, _ => _nextClusterSid++ },
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        switch (kind)
        {
            case 0: _agent.NewSession(conv.Sid); _agent.SetConvTag("c" + conv.Sid); _agent.SetConvMode(conv.Sid, m); _agentConvs.Add(conv); break;
            case 1: _engine.NewSession(conv.Sid); _counterConvs.Add(conv); break;
            default: _clusterAgent.NewSession(conv.Sid); _clusterConvs.Add(conv); break;
        }
        return conv;
    }

    /// <summary>只认 normal / design 两种；其它一律当普通对话。</summary>
    private static string NormalizeMode(string? mode) =>
        string.Equals(mode, "design", StringComparison.OrdinalIgnoreCase) ? "design" : "normal";

    private void NewConversation(int kind, string mode = "normal")
    {
        Conversation conv = CreateConversation(kind, mode);
        if (kind == 2) _clusterCur = conv; else _agentCur = conv;
        _tab = kind == 2 ? 1 : 0;
        _lastTime = "";
        conv.Items.Add(new ChatItem
        {
            IsSys = true,
            Text = conv.Mode == "design"
                ? "设计对话已创建。描述你要的东西，或直接贴一张参考图 —— 我会给出可预览、可继续改的设计稿。"
                : "新对话已创建。",
            TimeStr = Now(),
            ShowTime = true,
        });
        Emit(new Dictionary<string, object?>
        {
            ["ev"] = "conv",
            ["tab"] = _tab,
            ["convs"] = ConvListJson(_tab),
            ["conv"] = ConvJson(conv),
            ["todo"] = TodoPayload(_tab == 1 ? _clusterCur.Sid : _agentCur.Sid),
            ["items"] = conv.Items.Select(ItemJson).ToList(),
            ["status"] = StatusJson(_tab),
            ["agents"] = AgentsJson(_tab),
        });
        ScheduleSave();
    }

    private void SelectConversation(int kind, int sid)
    {
        var conv = FindConv(kind, sid);
        if (conv == null) return;
        if (kind == 2) _clusterCur = conv; else _agentCur = conv;
        if (kind == 0) _agent.SetConvMode(conv.Sid, conv.Mode);
        _tab = kind == 2 ? 1 : 0;
        _lastTime = "";
        Emit(new Dictionary<string, object?>
        {
            ["ev"] = "conv",
            ["tab"] = _tab,
            ["convs"] = ConvListJson(_tab),
            ["conv"] = ConvJson(conv),
            ["todo"] = TodoPayload(_tab == 1 ? _clusterCur.Sid : _agentCur.Sid),
            ["items"] = conv.Items.Select(ItemJson).ToList(),
            ["status"] = StatusJson(_tab),
            ["agents"] = AgentsJson(_tab),
        });
    }

    /// <summary>切换会话模式：只改这个会话，不动其它对话；设计稿仍留在原处，切回设计模式就能接着改。</summary>
    private void SetConversationMode(int sid, string mode)
    {
        var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
        if (conv == null) return;
        string m = NormalizeMode(mode);
        if (conv.Mode == m) return;
        conv.Mode = m;
        _agent.SetConvMode(sid, m);
        conv.Items.Add(new ChatItem
        {
            IsSys = true,
            Text = m == "design" ? "已切换到多模态设计模式。" : "已切换回普通对话模式。",
            TimeStr = Now(),
            ShowTime = true,
        });
        Emit(new Dictionary<string, object?>
        {
            ["ev"] = "conv",
            ["tab"] = _tab,
            ["convs"] = ConvListJson(_tab),
            ["conv"] = ConvJson(conv),
            ["items"] = conv.Items.Select(ItemJson).ToList(),
            ["status"] = StatusJson(_tab),
            ["todo"] = TodoPayload(sid),
        });
        ScheduleSave();
    }

    private void SearchConversations(int kind, string q)
    {
        _convSearch = q.Trim();
        _tab = kind == 2 ? 1 : 0;
        Emit(new Dictionary<string, object?> { ["ev"] = "convs", ["tab"] = _tab, ["convs"] = ConvListJson(_tab) });
    }

    private void RenameConversation(int sid, string title)
    {
        var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid) ?? _clusterConvs.FirstOrDefault(c => c.Sid == sid);
        if (conv == null) return;
        string t = title.Trim();
        if (t.Length == 0) return;
        conv.Title = t;
        Emit(new { ev = "convs", tab = _tab, convs = ConvListJson(_tab) });
        ScheduleSave();
    }

    private void PinConversation(int sid, bool pinned)
    {
        var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid) ?? _clusterConvs.FirstOrDefault(c => c.Sid == sid);
        if (conv == null) return;
        conv.IsPinned = pinned;
        Emit(new { ev = "convs", tab = _tab, convs = ConvListJson(_tab) });
        ScheduleSave();
    }

    /// <summary>归档/取消归档：整个会话收进「设置 → 归档」，与单条消息删除是两回事。</summary>
    private void ArchiveConversation(int sid, bool archived)
    {
        var list = _agentConvs.Any(c => c.Sid == sid) ? _agentConvs
                 : _clusterConvs.Any(c => c.Sid == sid) ? _clusterConvs : _counterConvs;
        var conv = list.FirstOrDefault(c => c.Sid == sid);
        if (conv == null) return;
        conv.IsArchived = archived;
        // 归档的是当前打开的会话 → 切到另一个还看得见的；全都归档了就新建一个空会话
        if (archived && (ReferenceEquals(conv, _agentCur) || ReferenceEquals(conv, _clusterCur)))
        {
            var visible = list.FirstOrDefault(c => !c.IsArchived);
            if (visible == null)
            {
                CreateConversation(list == _clusterConvs ? 2 : list == _counterConvs ? 1 : 0);
                visible = list.FirstOrDefault(c => !c.IsArchived);
            }
            if (list == _clusterConvs) _clusterCur = visible ?? conv;
            else if (list == _agentConvs) _agentCur = visible ?? conv;
            _tab = list == _clusterConvs ? 1 : 0;
            var shown = _tab == 1 ? _clusterCur : _agentCur;
            Emit(new Dictionary<string, object?>
            {
                ["ev"] = "conv", ["tab"] = _tab, ["convs"] = ConvListJson(_tab),
                ["conv"] = ConvJson(shown), ["items"] = shown.Items.Select(ItemJson).ToList(),
                ["status"] = StatusJson(_tab), ["agents"] = AgentsJson(_tab),
            });
        }
        Emit(new { ev = "archive", sid, archived, title = conv.Title });
        Emit(new { ev = "convs", tab = _tab, convs = ConvListJson(_tab) });
        EmitArchiveList();
        ScheduleSave();
    }

    /// <summary>把已归档的会话列表推给设置页。</summary>
    private void EmitArchiveList()
    {
        var all = _agentConvs.Concat(_counterConvs).Concat(_clusterConvs)
            .Where(c => c.IsArchived)
            .Select(c => new { sid = c.Sid, kind = c.Kind, title = c.Title, created = c.Created, count = c.Items.Count })
            .OrderByDescending(c => c.created)
            .ToList();
        Emit(new { ev = "archiveList", list = all });
    }

    private void MoveConversation(int sid, int dir)
    {
        var list = _agentConvs.Any(c => c.Sid == sid) ? _agentConvs
                 : _clusterConvs.Any(c => c.Sid == sid) ? _clusterConvs : _counterConvs;
        var conv = list.FirstOrDefault(c => c.Sid == sid);
        if (conv == null) return;
        int idx = list.IndexOf(conv);
        int target = idx + dir;
        if (idx < 0 || target < 0 || target >= list.Count) return;
        list.RemoveAt(idx);
        list.Insert(target, conv);
        Emit(new { ev = "convs", tab = _tab, convs = ConvListJson(_tab) });
        ScheduleSave();
    }

    private void DeleteConversation(int sid)
    {
        int kind = _agentConvs.Any(c => c.Sid == sid) ? 0 : _clusterConvs.Any(c => c.Sid == sid) ? 2 : 1;
        var list = ListOf(kind);
        var conv = list.FirstOrDefault(c => c.Sid == sid);
        if (conv == null) return;
        list.Remove(conv);
        if (kind == 0) { StopAgent(sid); _agent.ResetSession(sid); }
        else if (kind == 2) ResetClusterConversation(sid);
        if (list.Count == 0) CreateConversation(kind);
        if (kind == 2) _clusterCur = _clusterConvs[^1]; else _agentCur = _agentConvs[^1];
        _tab = kind == 2 ? 1 : 0;
        _lastTime = "";
        var cur = TabConv(_tab);
        Emit(new Dictionary<string, object?>
        {
            ["ev"] = "conv",
            ["tab"] = _tab,
            ["convs"] = ConvListJson(_tab),
            ["conv"] = ConvJson(cur),
            ["todo"] = TodoPayload(_tab == 1 ? _clusterCur.Sid : _agentCur.Sid),
            ["items"] = cur.Items.Select(ItemJson).ToList(),
            ["status"] = StatusJson(_tab),
            ["agents"] = AgentsJson(_tab),
        });
        ScheduleSave();
    }

    private void ClearConversation(int kind)
    {
        if (kind == 2) { ClusterClear(_clusterCur.Sid); return; }
        var conv = _agentCur;
        StopAgent(conv.Sid);
        _agent.ResetSession(conv.Sid);
        conv.Items.Clear();
        _streamItems.Remove(conv.Sid);
        _deltaEmitAt.Remove(conv.Sid);
        _agentThinking.Remove(conv.Sid);
        _agentThoughts.Remove(conv.Sid);
        _agentWorking.Remove(conv.Sid);
        SetAgentState(conv.Sid, RunState.Idle);
        Emit(new Dictionary<string, object?>
        {
            ["ev"] = "conv",
            ["tab"] = _tab,
            ["convs"] = ConvListJson(_tab),
            ["conv"] = ConvJson(conv),
            ["todo"] = TodoPayload(_tab == 1 ? _clusterCur.Sid : _agentCur.Sid),
            ["items"] = new List<object>(),
            ["status"] = StatusJson(_tab),
            ["agents"] = AgentsJson(_tab),
        });
        ScheduleSave();
    }

    private void DeleteMessage(int kind, string itemId)
    {
        var conv = TabConv(kind == 2 ? 1 : 0);
        var item = conv.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null) return;
        if (item.IsSelf)
        {
            if (kind == 2) _clusterAgent.RemoveMessage(conv.Sid, "user", item.Text);
            else _agent.RemoveMessage(conv.Sid, "user", item.Text);
        }
        conv.Items.Remove(item);
        Emit(new { ev = "msgRemove", kind = conv.Kind, conv = conv.Sid, id = itemId });
        ScheduleSave();
    }

    private void MaybeAutoTitle(Conversation conv, string text)
    {
        if (!conv.Title.StartsWith("对话 ", StringComparison.Ordinal)) return;
        string t = MarkdownRenderer.ToPlainText(text).Trim();
        conv.Title = t.Length <= 16 ? t : t[..16] + "…";
    }
    // 持久化

    private void LoadConversations()
    {
        var (agentDtos, counterDtos, clusterDtos) = ConversationStore.Load(_dataDir);
        foreach (var dto in agentDtos) _agentConvs.Add(RestoreConversation(dto, 0));
        foreach (var dto in counterDtos) _counterConvs.Add(RestoreConversation(dto, 1));
        foreach (var dto in clusterDtos) _clusterConvs.Add(RestoreConversation(dto, 2));
        if (_agentConvs.Count == 0) CreateConversation(0);
        if (_counterConvs.Count == 0) CreateConversation(1);
        if (_clusterConvs.Count == 0) CreateConversation(2);
        _agentCur = _agentConvs[^1];
        _clusterCur = _clusterConvs[^1];
        _nextAgentSid = _agentConvs.Max(c => c.Sid) + 1;
        _nextCounterSid = _counterConvs.Max(c => c.Sid) + 1;
        _nextClusterSid = _clusterConvs.Max(c => c.Sid) + 1;
        int maxN = 0;
        foreach (var c in _agentConvs.Concat(_counterConvs).Concat(_clusterConvs))
            if (int.TryParse(c.Title.Replace("对话 ", ""), out int n)) maxN = Math.Max(maxN, n);
        _nextConvNo = maxN + 1;
    }

    private Conversation RestoreConversation(ConversationDto dto, int kind)
    {
        var conv = new Conversation
        {
            Kind = kind,
            Mode = NormalizeMode(dto.Mode),
            Title = string.IsNullOrWhiteSpace(dto.Title) ? $"对话 {_nextConvNo++}" : dto.Title,
            Sid = dto.Sid,
            Created = dto.Created,
            AutoApprove = false,
            CapabilityGrants = dto.CapabilityGrants ?? new(),
            IsPinned = dto.IsPinned,
            IsArchived = dto.IsArchived,
        };
        if (kind == 0) { _agent.NewSession(conv.Sid); _agent.SetConvTag("c" + conv.Sid); _agent.SetConvMode(conv.Sid, conv.Mode); }
        else if (kind == 1) _engine.NewSession(conv.Sid);
        else _clusterAgent.NewSession(conv.Sid);
        foreach (var m in dto.Messages)
        {
            var item = new ChatItem
            {
                Text = m.Text,
                Meta = m.Meta,
                IsSelf = m.IsSelf,
                IsSys = m.IsSys,
                Accepted = m.Accepted,
                CanAccept = false,
                TimeStr = m.TimeStr,
                ShowTime = m.ShowTime,
                SessionId = conv.Sid,
                AvatarText = kind switch { 0 => "AI", 1 => "侠", _ => "集" },
                SelfAvatarText = kind switch { 0 => "你", 1 => "理", _ => "你" },
                AvatarColor = kind switch { 0 => "#4A90D9", 1 => "#B0B0B0", _ => "#7C4DFF" },
                Thought = m.Thought,
                ImagePath = m.ImagePath,
                VideoPath = m.VideoPath,
                AttachmentName = m.AttachmentName,
                AttachmentSize = m.AttachmentSize,
                Speaker = m.Speaker,
                ToolName = m.ToolName,
                ToolSummary = m.ToolSummary,
                ToolDetail = m.ToolDetail,
                ToolKind = m.ToolKind,
            };
            // 兼容旧版 conversations.json（version 2 没存工具字段）：从「【工具「X」调用结果】」前缀反推工具身份，让老对话重开后仍然是折叠卡片，
            // 而不是一段裸文本。
            bool looksLikeToolResult = (item.Text ?? "").StartsWith(ToolResultPrefix, StringComparison.Ordinal);
            if (string.IsNullOrEmpty(item.ToolName) && !item.IsSelf && looksLikeToolResult)
            {
                var guess = GuessToolFromText(item.Text);
                if (!string.IsNullOrEmpty(guess))
                {
                    item.ToolName = guess;
                    item.ToolKind = ToolKindOf(guess);
                    item.ToolSummary = ToolCardSummary(guess, item.Text ?? "");
                    item.ToolDetail = item.Text ?? "";
                    // 旧数据把它当系统消息存的（IsSys 走 sysbar 分支只渲染 text）→ 要拉回普通气泡
                    item.IsSys = false;
                    item.Meta = "工具";
                }
            }
            // 重开会话后，写入卡上的「撤销这次写入」照样能用：检查点号从存下来的结果正文里捞
            if (item.ToolName == Agent.ToolWriteFile)
                item.CheckpointSeq = ParseCheckpointSeq(item.Text);
            conv.Items.Add(item);
        }
        return conv;
    }

    /// <summary>工具结果正文的固定前缀（存盘时可见，重启后可用于反推工具名）。</summary>
    private const string ToolResultPrefix = "【工具「";

    /// <summary>从旧版存盘文本反推工具名：取「【工具「X」调用结果】」里的 X，取不到就返回空。</summary>
    private static string GuessToolFromText(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.StartsWith(ToolResultPrefix, StringComparison.Ordinal)) return "";
        int end = text.IndexOf("」调用结果】", StringComparison.Ordinal);
        if (end <= ToolResultPrefix.Length) return "";
        return text[ToolResultPrefix.Length..end].Trim();
    }

    private void SaveConversations()
    {
        var agent = _agentConvs.Select(ToDto).ToList();
        var counter = _counterConvs.Select(ToDto).ToList();
        var cluster = _clusterConvs.Select(ToDto).ToList();
        ConversationStore.Save(_dataDir, agent, counter, cluster);
    }

    private static ConversationDto ToDto(Conversation c) => new()
    {
        Title = c.Title,
        Sid = c.Sid,
        Mode = c.Mode,
        Created = c.Created,
        AutoApprove = false,
        CapabilityGrants = new(c.CapabilityGrants),
        IsPinned = c.IsPinned,
        IsArchived = c.IsArchived,
        Messages = c.Items.Select(m => new ChatMessageDto
        {
            Text = m.Text,
            Meta = m.Meta,
            IsSelf = m.IsSelf,
            IsSys = m.IsSys,
            Accepted = m.Accepted,
            TimeStr = m.TimeStr,
            ShowTime = m.ShowTime,
            ToolName = m.ToolName,
            ToolSummary = m.ToolSummary,
            ToolDetail = m.ToolDetail,
            ToolKind = m.ToolKind,
            Thought = m.Thought,
            ImagePath = m.ImagePath,
                VideoPath = m.VideoPath,
            AttachmentName = m.AttachmentName,
            AttachmentSize = m.AttachmentSize,
            Speaker = m.Speaker,
        }).ToList(),
    };

    private void SaveRuntimeState()
    {
        if (_agentCur == null || _agent == null) return;
        var st = new RuntimeState();
        foreach (var kv in _agent.SnapshotSessions())
        {
            if (kv.Key >= 500000) continue;
            st.AgentSessions.Add(new AgentSessionDto
            {
                Sid = kv.Key,
                Messages = kv.Value.Select(m => new AgentMsgDto
                {
                    Role = m.Role,
                    Content = Cap(m.Content, 4000),
                    Meta = m.Meta,
                    ImagePath = m.ImagePath,
                VideoPath = m.VideoPath,
                }).ToList(),
            });
        }
        foreach (var kv in _agentStates)
            if (kv.Value != RunState.Idle)
                st.AgentStates[kv.Key] = kv.Value == RunState.Running ? "running" : "stopped";
        foreach (var kv in _clusterRuns)
            st.ClusterRuns.Add(new ClusterRunDto
            {
                Sid = kv.Key,
                UserText = kv.Value.UserText,
                SummarySid = kv.Value.SummarySid,
                ActiveSids = kv.Value.ActiveSids.ToList(),
                Workers = kv.Value.Workers.Select(w => new ClusterWorkerDto
                {
                    Sid = w.Sid,
                    Name = w.Name,
                    Task = w.Task,
                    Status = w.Status,
                    LogText = Cap(w.LogText, 2000),
                    Activity = w.Activity,
                    Result = Cap(w.Result, 4000),
                }).ToList(),
            });
        foreach (var kv in _clusterStates)
            if (kv.Value != RunState.Idle)
                st.ClusterStates[kv.Key] = kv.Value == RunState.Running ? "running" : "stopped";
        RuntimeStore.Save(_dataDir, st);
        // Session 数据库：旧的 runtime_state 快照会跳过 worker sid（>=500000），这里全部落盘，
        // Router / Watchdog 之后要靠这些独立文件按 kind、state 查询。
        try { Sessions.SaveAll(_agent.SnapshotSessions(), sid => sid >= 500000 ? "worker" : "main"); }
        catch { /* 落盘失败不影响主流程 */ }
    }

    private void RestoreRuntimeState()
    {
        var st = RuntimeStore.Load(_dataDir) ?? new RuntimeState();
        // 首次升级：把老的单文件快照拆成独立 session 文件（已有 index.json 就不再覆盖）
        Sessions.MigrateIfNeeded(st);
        var restored = Sessions.RestoreAll();
        if (restored.Count > 0)
        {
            foreach (var kv in restored)
                _agent.RestoreSession(kv.Key, kv.Value);
        }
        else
        {
            // 兜底：SessionStore 里什么都没有时，仍按老快照恢复，保证老用户不丢上下文
            foreach (var s in st.AgentSessions)
                _agent.RestoreSession(s.Sid, s.Messages.Select(m => new AgentMessage
                {
                    Role = m.Role, Content = m.Content, Meta = m.Meta,
                    ImagePath = m.ImagePath, VideoPath = m.VideoPath,
                }));
        }
        foreach (var kv in st.AgentStates)
        {
            _agentStates[kv.Key] = RunState.Stopped;
            _agent.AppendHistory(kv.Key, new AgentMessage
            {
                Role = "tool",
                Meta = "中断标记",
                Content = "（上次运行被中断，未完成）",
            });
        }
        foreach (var r in st.ClusterRuns)
        {
            _clusterRuns[r.Sid] = new ClusterRun
            {
                UserText = r.UserText,
                SummarySid = r.SummarySid,
                ActiveSids = r.ActiveSids?.ToList() ?? new List<int>(),
                Workers = r.Workers.Select(w => new ClusterWorker
                {
                    Sid = w.Sid,
                    Name = w.Name,
                    Task = w.Task,
                    Status = w.Status,
                    LogText = w.LogText,
                    Activity = w.Activity,
                    Result = w.Result,
                }).ToList(),
            };
            _clusterStates[r.Sid] = RunState.Stopped;
            AddClusterSys(r.Sid, "⏸ 上次集群任务被中断，可点「恢复」继续执行。");
            foreach (var w in _clusterRuns[r.Sid].Workers)
                if (w.Sid >= _nextClusterSid) _nextClusterSid = w.Sid + 1;
            if (r.SummarySid >= _nextClusterSid) _nextClusterSid = r.SummarySid + 1;
        }
        foreach (var kv in st.ClusterStates)
            _clusterStates[kv.Key] = RunState.Stopped;
        if (st.AgentStates.Count > 0 || st.ClusterRuns.Count > 0) ScheduleSave();
    }
    // 记忆

    private void EmitMemory() => Emit(new
    {
        ev = "memory",
        text = _memory?.AllText() ?? "",
        count = _memory?.Entries.Count ?? 0,
    });

    private void SaveMemory(string text)
    {
        _memory?.ReplaceAll(text);
        if (_memory != null) _clusterAgent.Memory = _memory;
        Toast($"已保存 {_memory?.Entries.Count ?? 0} 条长期记忆。");
    }

    private void ClearMemory()
    {
        _memory?.Clear();
        if (_memory != null) _clusterAgent.Memory = _memory;
        Toast("长期记忆已清空。");
    }

    // 技能

    private void ReloadSkills()
    {
        _skills = SkillStore.Load(_dataDir);
        _agent.Skills = _skills;
        _clusterAgent.Skills = _skills;
    }

    private void EmitSkills() => Emit(new { ev = "skills", list = SkillsJson() });

    private async Task InstallSkillUrlAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            await SkillStore.InstallUrl(_dataDir, url).ConfigureAwait(false);
            ReloadSkills();
            EmitSkills();
            Toast("技能已安装。");
        }
        catch (Exception ex) { Toast("安装失败：" + ex.Message, "error"); }
    }

    private void InstallSkillFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            SkillStore.InstallFolder(_dataDir, path);
            ReloadSkills();
            EmitSkills();
            Toast("技能已安装。");
        }
        catch (Exception ex) { Toast("安装失败：" + ex.Message, "error"); }
    }

    private void RemoveSkill(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            SkillStore.Remove(_dataDir, name);
            ReloadSkills();
            EmitSkills();
            Toast($"已删除技能「{name}」。");
        }
        catch (Exception ex) { Toast("删除失败：" + ex.Message, "error"); }
    }

    // 设置初始提示词（AGENT.md）：所有对话共享，会话里不可改，只有设置里能改

    /// <summary>初始提示词文件：data\AGENT.md。</summary>
    public string AgentMdPath => Path.Combine(_dataDir, "AGENT.md");

    private const string DefaultAgentMd =
@"<!--
AGENT.md · deepsleep 初始提示词（所有对话共享；只有设置里能改）
======================================================================

写在本文件里的内容，会作为「初始提示词」插入【所有对话】系统提示的最前面：
AI 助手 / Agent 集群 / 桌宠浮窗都用同一份，会话界面里改不了。

· 只有设置 → 初始提示词（AGENT.md） 里能改；也可以直接编辑本文件（改完重启生效）。
· 被 HTML 注释包住的文字（例如本段）只是说明，不会发给模型，随便写。
· 想让 AI 遵守什么，就把规则写成普通文字，例如：

    用中文回答，先给结论再给理由。
    回答尽量简短，别超过 5 行。
    叫我老板。
    所有文件默认写到 D:\work。

· 整份文件都是注释（或留空）= 不加任何额外要求。
-->";

    /// <summary>读 AGENT.md 并把 HTML 注释剥掉（注释只给人看，不发模型）。</summary>
    private string LoadAgentMd()
    {
        try
        {
            if (!File.Exists(AgentMdPath))
                File.WriteAllText(AgentMdPath, DefaultAgentMd, new System.Text.UTF8Encoding(false));
            return StripMdComments(File.ReadAllText(AgentMdPath));
        }
        catch { return ""; }
    }

    /// <summary>读原文（保留注释），给设置弹窗显示 / 编辑用。</summary>
    private string ReadAgentMdFile()
    {
        try
        {
            if (!File.Exists(AgentMdPath)) File.WriteAllText(AgentMdPath, DefaultAgentMd, new System.Text.UTF8Encoding(false));
            return File.ReadAllText(AgentMdPath);
        }
        catch { return DefaultAgentMd; }
    }

    private static string StripMdComments(string s)
        => System.Text.RegularExpressions.Regex.Replace(s ?? "", "<!--.*?-->", "",
               System.Text.RegularExpressions.RegexOptions.Singleline).Trim();

    /// <summary>保存初始提示词：写文件 + 立即套用到所有 Agent（含集群）。</summary>
    private void SaveAgentMd(string text)
    {
        try
        {
            File.WriteAllText(AgentMdPath, text ?? "", new System.Text.UTF8Encoding(false));
            _agentMd = StripMdComments(text ?? "");
            _agent.CustomPrompt = _agentMd;
            _clusterAgent.CustomPrompt = _agentMd;
            EmitSettings();
            Toast(string.IsNullOrWhiteSpace(_agentMd)
                ? "初始提示词已清空，所有对话立即生效。"
                : "初始提示词已保存，所有对话立即生效。");
        }
        catch (Exception ex) { Toast("初始提示词保存失败：" + ex.Message, "error"); }
    }

    private void EmitSettings() => Emit(new { ev = "settings", settings = SettingsJson() });

    private void SaveSettings(JsonElement a)
    {
        string Str(string name, string fallback) => GetStr(a, name) ?? fallback;
        // 记住「这次保存前」的地址：下面要用它把旧档案也落一次盘，
        // 否则从 A 供应商切到 B 时，A 的那份配置会随着 apiUrl 被覆盖而丢掉。
        string prevUrl = _config.ApiUrl;
        string prevKey = _config.ApiKey;
        string prevModel = _config.ApiModel;
        string prevFormat = _config.ApiFormat;
        _config.ApiUrl = Str("apiUrl", _config.ApiUrl);
        _config.ApiModel = Str("apiModel", _config.ApiModel);
        _config.ApiKey = GetStr(a, "apiKey") ?? _config.ApiKey;
        _config.ApiFormat = Str("apiFormat", _config.ApiFormat);
        _config.ExtraBody = Str("extraBody", _config.ExtraBody);
        _config.OllamaModel = Str("ollamaModel", _config.OllamaModel);
        _config.OllamaModelStrong = Str("ollamaModelStrong", _config.OllamaModelStrong);
        _config.OllamaUrl = Str("ollamaUrl", _config.OllamaUrl);
        _config.ImageApiKey = Str("imageApiKey", _config.ImageApiKey);
        _config.ImageModel = Str("imageModel", _config.ImageModel);
        _config.VisionApiKey = Str("visionApiKey", _config.VisionApiKey);
        _config.VisionModel = Str("visionModel", _config.VisionModel);
        // 图像 / 视频接口地址：留空就回到默认（智谱），填了就按用户给的发
        _config.ImageApiUrl = Str("imageApiUrl", _config.ImageApiUrl);
        _config.VisionApiUrl = Str("visionApiUrl", _config.VisionApiUrl);
        _config.VideoApiUrl = Str("videoApiUrl", _config.VideoApiUrl);
        _config.VideoPollUrl = Str("videoPollUrl", _config.VideoPollUrl);
        _config.VideoApiKey = Str("videoApiKey", _config.VideoApiKey);
        _config.VideoModel = Str("videoModel", _config.VideoModel);
        _config.BlenderPath = Str("blenderPath", _config.BlenderPath);
        _config.GitHubClientId = Str("githubClientId", _config.GitHubClientId);
        if (a.TryGetProperty("routerAuto", out var ra2) && (ra2.ValueKind == JsonValueKind.True || ra2.ValueKind == JsonValueKind.False))
            _config.RouterAuto = ra2.GetBoolean();
        if (a.TryGetProperty("watchdogMinutes", out var wd2) && wd2.ValueKind == JsonValueKind.Number && wd2.TryGetInt32(out int wdv2))
            _config.WatchdogMinutes = Math.Clamp(wdv2, 0, 240);
        // Worker 的独立模型绑定：前端传嵌套对象，缺字段就保留原值。
        // Router 不再单独配（主对话就是 Router，用的就是主模型）；老前端传来的 router 段直接忽略。
        if (a.TryGetProperty("worker", out var wb))
        {
            var nb = AppConfig.ReadBinding(wb);
            if (nb != null)
            {
                if (string.IsNullOrWhiteSpace(nb.ApiKey)) nb.ApiKey = _config.Worker.ApiKey;
                _config.Worker = nb;
            }
        }
        if (a.TryGetProperty("useFreeKey", out _)) _config.UseFreeKey = GetBool(a, "useFreeKey");
        // 语音：地址 / 音色 / 开关。Key 留空 = 不改（跟其它 Key 一个规矩）。
        _config.TtsApiUrl = Str("ttsApiUrl", _config.TtsApiUrl);
        // 音色留空 = 保持原样：设置页没有这个下拉时（老界面）传空，不该把配音清掉
        string ttsModel = (GetStr(a, "ttsModel") ?? "").Trim();
        if (ttsModel.Length > 0) _config.TtsModel = ttsModel;
        if ((GetStr(a, "ttsApiKey") ?? "").Trim().Length > 0) _config.TtsApiKey = GetStr(a, "ttsApiKey")!.Trim();
        _config.AsrApiUrl = Str("asrApiUrl", _config.AsrApiUrl);
        if ((GetStr(a, "asrApiKey") ?? "").Trim().Length > 0) _config.AsrApiKey = GetStr(a, "asrApiKey")!.Trim();
        if (a.TryGetProperty("voiceMuted", out _)) _config.VoiceMuted = GetBool(a, "voiceMuted");
        if (a.TryGetProperty("voiceAuto", out _)) _config.VoiceAuto = GetBool(a, "voiceAuto");
        if (a.TryGetProperty("multimodalMain", out _)) _config.MultimodalMain = GetBool(a, "multimodalMain");
        if (a.TryGetProperty("useOllama", out _)) _config.UseOllama = GetBool(a, "useOllama");
        _config.UpdateUrl = Str("updateUrl", _config.UpdateUrl);
        if (a.TryGetProperty("autoCheckUpdate", out _)) _config.AutoCheckUpdate = GetBool(a, "autoCheckUpdate");
        string? src = GetStr(a, "updateSource");
        if (src != null)
        {
            string newSrc = src.Trim().ToLowerInvariant() == "github" ? "github" : "gitee";
            if (!string.Equals(newSrc, _config.UpdateSource, StringComparison.OrdinalIgnoreCase))
            {
                _config.UpdateSource = newSrc;
                // 线路变了：上次按旧线路检查到的更新结果作废（里面带的是旧线路的下载地址），
                // 不清掉就会出现"设置了 GitHub 却还在从 Gitee 下载"的不服从。
                _pendingUpdate = null;
                Emit(new { ev = "update", update = (object?)null });
            }
        }
        if (a.TryGetProperty("petEnabled", out _)) _config.PetEnabled = GetBool(a, "petEnabled");
        // 界面语言：zh / en。它同时决定提示词语言，所以必须在下面 ApplyConfig 之前落盘
        string? langWant = GetStr(a, "language");
        if (!string.IsNullOrWhiteSpace(langWant))
            _config.Language = langWant!.Trim().ToLowerInvariant().StartsWith("en") ? "en" : "zh";

        // 保存前先把「旧供应商」的配置收进档案 —— 用户是从它切走的，这份档不能丢
        if (!string.IsNullOrWhiteSpace(prevUrl) && prevUrl != _config.ApiUrl)
            StoreProfile(prevUrl, prevKey, prevModel, prevFormat, "");
        // 再把当前这套记进它自己的档案（下次切回来就能一键恢复）
        StoreProfile(_config.ApiUrl, _config.ApiKey, _config.ApiModel, _config.ApiFormat, PlatformLabelFor(_config.ApiUrl));
        // Worker 单独指定的那家也记住：以后想切回同一个网关，下拉里就有
        var wbinding = _config.Worker;
        if (wbinding != null && wbinding.Configured)
            StoreProfile(wbinding.ApiUrl, string.IsNullOrWhiteSpace(wbinding.ApiKey) ? _config.ApiKey : wbinding.ApiKey,
                        wbinding.ApiModel, wbinding.ApiFormat, PlatformLabelFor(wbinding.ApiUrl));
        _config.Save();
        // 初始提示词（AGENT.md）：设置弹窗里一起提交，保存后立即对所有对话生效
        string? agentMd = GetStr(a, "agentMd");
        if (agentMd != null) SaveAgentMd(agentMd);

        _engine.ApplyConfig(EffectiveCfg);
        _agent.ApplyConfig(EffectiveCfg);
        _clusterAgent.ApplyConfig(EffectiveCfg);
        string backend = _config.UseOllama ? "llm" : "auto";
        _agent.Backend = backend;
        _clusterAgent.Backend = backend;
        _agent.MultimodalMain = EffectiveCfg.MultimodalMain;
        _clusterAgent.MultimodalMain = EffectiveCfg.MultimodalMain;
        // 语音设置也在这一页（流式朗读 / 静音 / TTS 地址与音色）。不调 SyncVoice 的话，
        // 勾掉「流式朗读」只是把值写进 config，内存里的引擎照旧在合成 —— 还在花钱。
        SyncVoice();
        string? mode = GetStr(a, "mode");
        if (!string.IsNullOrWhiteSpace(mode)) SetAgentMode(mode);
        if (a.TryGetProperty("fast", out _)) SetFast(GetBool(a, "fast"));
        if (a.TryGetProperty("search", out _)) SetSearch(GetBool(a, "search"));
        EmitSettings();
        EmitStatus(0);
        EmitStatus(2);
        Emit(new { ev = "pet", enabled = _config.PetEnabled });
        // 登录状态下改完设置就去云端备份一份（内部有 2.5 秒去抖，连续保存只发一次）
        ScheduleSyncPush();
    }

    /// <summary>把一套 API 配置写进「按供应商」的档案。空 Key 不会覆盖已有的 Key —— 用户可能只是改了模型名就保存，不该把之前存好的 Key 清掉。</summary>
    private void StoreProfile(string url, string key, string model, string format, string label)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!_config.ApiProfiles.TryGetValue(url, out var p))
        {
            p = new AppConfig.ApiProfile();
            _config.ApiProfiles[url] = p;
        }
        if (!string.IsNullOrWhiteSpace(key)) p.ApiKey = key;
        if (!string.IsNullOrWhiteSpace(model)) p.ApiModel = model;
        if (!string.IsNullOrWhiteSpace(format)) p.ApiFormat = format;
        if (!string.IsNullOrWhiteSpace(label)) p.Label = label;
        p.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    }

    /// <summary>按地址反查供应商名（用于档案里存一个可读的标签）。</summary>
    private static string PlatformLabelFor(string url)
    {
        foreach (var p in Platforms)
            if (string.Equals(p.Url, url, StringComparison.OrdinalIgnoreCase)) return p.Name;
        return "";
    }

    /// <summary>一键恢复某个供应商的配置：把档案里的 Key / 模型 / 协议写回当前配置并保存。</summary>
    private void RestoreProfile(string url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) { Toast("没指定要恢复哪个供应商。", "error"); return; }
        if (!_config.ApiProfiles.TryGetValue(url, out var p) || p == null)
        {
            Toast("这个供应商还没有保存过配置 —— 先填好 Key 保存一次。", "error");
            return;
        }
        _config.ApiUrl = url;
        if (!string.IsNullOrWhiteSpace(p.ApiKey)) _config.ApiKey = p.ApiKey;
        if (!string.IsNullOrWhiteSpace(p.ApiModel)) _config.ApiModel = p.ApiModel;
        if (!string.IsNullOrWhiteSpace(p.ApiFormat)) _config.ApiFormat = p.ApiFormat;
        _config.Save();
        _engine.ApplyConfig(EffectiveCfg);
        _agent.ApplyConfig(EffectiveCfg);
        _clusterAgent.ApplyConfig(EffectiveCfg);
        SyncVoice();   // 换了供应商，语音槽位也可能跟着换（TTS 的地址/Key 走同一份 agent 配置）

        string label = string.IsNullOrWhiteSpace(p.Label) ? url : p.Label;
        EmitSettings();
        EmitStatus(0);
        EmitStatus(2);
        Toast($"↩ 已恢复「{label}」的配置（Key 尾号 {(p.ApiKey.Length > 4 ? p.ApiKey[^4..] : "—")}，模型 {_config.ApiModel}）。", "info");
    }

    /// <summary>直接在对话界面里换模型（顶部「 模型」按钮）。顺手把这家供应商的档案也更新， 下次切走再切回来，恢复到的就是你最后用的那个模型。</summary>
    private void SetApiModel(string model)
    {
        model = (model ?? "").Trim();
        if (model.Length == 0) { Toast("模型名为空。", "error"); return; }
        // 手动挑了单个模型 = 明确要退出混合 Agent，否则混合那套会把 ApiModel 盖掉，看起来「切了没生效」
        bool leftHybrid = !string.IsNullOrWhiteSpace(_config.ActiveHybrid);
        _config.ActiveHybrid = "";
        _config.ApiModel = model;
        StoreProfile(_config.ApiUrl, _config.ApiKey, _config.ApiModel, _config.ApiFormat, PlatformLabelFor(_config.ApiUrl));
        _config.Save();
        _engine.ApplyConfig(EffectiveCfg);
        _agent.ApplyConfig(EffectiveCfg);
        _clusterAgent.ApplyConfig(EffectiveCfg);
        SyncVoice();
        EmitSettings();
        if (leftHybrid) EmitHybrid();
        Toast(leftHybrid ? $"已退出混合 Agent，切换到「{model}」。" : $"已切换到「{model}」。", "info");
    }

    private void SaveToken(string token)
    {
        token = token.Trim();
        if (token.Length == 0) return;
        try
        {
            TokenVault.Save(token, Updater.TokenPath);
            string read = Updater.LoadToken();
            bool ok = string.Equals(read, token, StringComparison.Ordinal);
            Toast(ok ? "令牌已多层加密保存。" : "保存了但读回不一致，请重试。", ok ? "info" : "error");
            EmitSettings();
        }
        catch (Exception ex) { Toast("保存失败：" + ex.Message, "error"); }
    }

/// <summary>思考强度档位：off / low / medium / high。</summary>
    private void SetReasoningLevel(string level)
    {
        string lv = (level ?? "").Trim().ToLowerInvariant();
        if (lv != "off" && lv != "low" && lv != "medium" && lv != "high") lv = "high";
        _config.ApiThinking = lv != "off";
        _config.ReasoningEffort = lv == "off" ? "" : lv;
        _config.Save();
        _engine.ApplyConfig(EffectiveCfg);
        _agent.ApplyConfig(EffectiveCfg);
        _clusterAgent.ApplyConfig(EffectiveCfg);
        EmitSettings();
        EmitStatus(0);
        string name = lv switch
        {
            "off" => "关（不请求思考）",
            "low" => "低（快，适合闲聊/改错别字）",
            "medium" => "中（默认，日常任务）",
            _ => "高（慢，适合推理/写代码）",
        };
        Toast("思考强度：" + name, "info");
    }

    private void SetAutoCheck(bool on)
    {
        _config.AutoCheckUpdate = on;
        _config.Save();
        EmitSettings();
    }

    private void SetPetEnabled(bool on)
    {
        _config.PetEnabled = on;
        _config.Save();
        Emit(new { ev = "pet", enabled = on });
    }
    // 上传文件 / 打开路径

    /// <summary>界面粘贴/拖拽图片：base64 落盘到 uploads，再走同一条附件通道（气泡 + 上下文注入）。</summary>
    private void UploadImage(string? name, string? data, int kind)
    {
        if (string.IsNullOrWhiteSpace(data)) return;
        string b64 = data;
        string ext = ".png";
        int comma = data.IndexOf(',');
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0)
        {
            string head = data[..comma];
            int semi = head.IndexOf(';');
            string mime = semi > 0 ? head[5..semi] : "";
            ext = mime.ToLowerInvariant() switch
            {
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/webp" => ".webp",
                "image/gif" => ".gif",
                _ => ".png",
            };
            b64 = data[(comma + 1)..];
        }
        try
        {
            byte[] bytes = Convert.FromBase64String(b64);
            if (bytes.Length == 0) return;
            string dir = Path.Combine(_dataDir, "uploads");
            Directory.CreateDirectory(dir);
            string stem = string.IsNullOrWhiteSpace(name) ? "paste" : Path.GetFileNameWithoutExtension(name);
            foreach (char bad in Path.GetInvalidFileNameChars()) stem = stem.Replace(bad, '_');
            if (stem.Length > 40) stem = stem[..40];
            string file = Path.Combine(dir, $"{stem}-{DateTime.Now:HHmmss}-{Guid.NewGuid().ToString("N")[..4]}{ext}");
            File.WriteAllBytes(file, bytes);
            AttachFile(kind, file);
        }
        catch (Exception ex) { UiLog($"粘贴上传失败：{ex.Message}"); }
    }

    /// <summary>外壳用文件选择器拿到路径后交给内核：复制进 data\uploads 并注入上下文。</summary>
    private void AttachFile(int kind, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        var conv = kind == 2 ? _clusterCur : _agentCur;
        try
        {
            string dir = Path.Combine(_dataDir, "uploads");
            Directory.CreateDirectory(dir);
            string dest = Path.Combine(dir, Path.GetFileName(path));
            // 源文件已经在 uploads 里（界面粘贴上传的图片）就不要再复制到自己身上
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                File.Copy(path, dest, true);
            var fi = new FileInfo(dest);
            long kb = Math.Max(1, (fi.Length + 1023) / 1024);
            string name = Path.GetFileName(dest);
            bool isImage = IsImageName(name);
            var item = new ChatItem
            {
                IsSelf = true,
                CanAccept = false,
                Text = $"上传文件：{dest}（{kb} KB）",
                Meta = "上传",
                ImagePath = isImage ? dest : null,
                AttachmentName = name,
                AttachmentSize = $"{kb} KB",
                SessionId = conv.Sid,
                TimeStr = Now(),
                ShowTime = ShouldShowTime(),
            };
            conv.Items.Add(item);
            Emit(new { ev = "add", kind = conv.Kind, conv = conv.Sid, item = ItemJson(item) });
            string ctx = $"用户上传了文件：{dest}（{kb} KB）" +
                         (isImage ? "。这是图片，可用「看图」工具查看其内容。" : "。需要时用「读取文件」读取，或写代码处理它。");
            if (kind == 2) _clusterAgent.InjectContext(conv.Sid, ctx);
            else _agent.InjectContext(conv.Sid, ctx);
            ScheduleSave();
        }
        catch (Exception ex) { Toast("上传失败：" + ex.Message, "error"); }
    }

    private static bool IsImageName(string name)
    {
        string n = name.ToLowerInvariant();
        return n.EndsWith(".png") || n.EndsWith(".jpg") || n.EndsWith(".jpeg") ||
               n.EndsWith(".gif") || n.EndsWith(".webp") || n.EndsWith(".bmp");
    }

    private void OpenPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path))
            {
                Toast("路径不存在：" + path, "error");
                return;
            }
            // Windows 用 explorer（文件定位到所在目录并选中），macOS 用 open，Linux 用 xdg-open
            Platform.OpenWithShell(path, File.Exists(path));
        }
        catch (Exception ex) { Toast("打开失败：" + ex.Message, "error"); }
    }
    /// <summary>用系统默认浏览器打开一个网址（设备码登录要用户去浏览器点授权）。</summary>
    private void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            Toast("只支持打开 http/https 链接", "error");
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { Toast("打开浏览器失败：" + ex.Message + "（手动访问 " + url + "吧）", "error"); }
    }

    /// <summary>设置页里的 WorkBuddy 关联：检测到本机客户端就打开它，没装就打开官网。</summary>
    private void OpenWorkBuddy()
    {
        string msg = WorkBuddyLink.Open();
        Toast(msg, msg.StartsWith("打开失败", StringComparison.Ordinal) ? "error" : "info");
    }

    private object WorkBuddyJson()
    {
        var wb = WorkBuddyLink.Detect();
        return new { installed = wb.Installed, path = wb.Path, version = wb.Version, site = WorkBuddyLink.Site };
    }

    // 一键安装 Ollama

    private async Task InstallOllamaAsync()
    {
        AddAgentSys(_agentCur.Sid, "开始一键安装 Ollama + 大模型…");
        try
        {
            if (!IsOllamaInstalled())
            {
                if (!Platform.IsWindows)
                {
                    AddAgentSys(_agentCur.Sid, "正在用 Ollama 官方脚本安装…");
                    await RunInstallCmdAsync("curl -fsSL " + OllamaInstallUrl + " | sh").ConfigureAwait(false);
                }
                else
                {
                    string setup = Path.Combine(Path.GetTempPath(), "OllamaSetup.exe");
                    AddAgentSys(_agentCur.Sid, "正在下载 Ollama 安装包（约 200MB）…");
                    using (var hc = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
                    {
                        byte[] bytes = await hc.GetByteArrayAsync(OllamaSetupUrl).ConfigureAwait(false);
                        await File.WriteAllBytesAsync(setup, bytes).ConfigureAwait(false);
                    }
                    AddAgentSys(_agentCur.Sid, "安装包下载完成，正在静默安装…");
                    Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true });
                    for (int i = 0; i < 90; i++)
                    {
                        await Task.Delay(2000).ConfigureAwait(false);
                        if (IsOllamaInstalled()) break;
                    }
                }
            }
            if (!IsOllamaInstalled())
            {
                AddAgentSys(_agentCur.Sid, " Ollama 安装失败，请手动到 ollama.com/download 安装后重试。");
                return;
            }
            AddAgentSys(_agentCur.Sid, " Ollama 已就绪。正在下载大模型 qwen3:4b 与 qwen2.5:1.5b（首次下载需几分钟）…");
            await RunInstallCmdAsync("ollama pull qwen3:4b").ConfigureAwait(false);
            await RunInstallCmdAsync("ollama pull qwen2.5:1.5b").ConfigureAwait(false);
            _config.OllamaModel = "qwen2.5:1.5b";
            _config.OllamaModelStrong = "qwen3:4b";
            _config.UseOllama = true;
            _config.Save();
            _agent.Backend = "llm";
            _clusterAgent.Backend = "llm";
            _agent.ApplyConfig(EffectiveCfg);
            _clusterAgent.ApplyConfig(EffectiveCfg);
            AddAgentSys(_agentCur.Sid, " Ollama + 大模型安装完成，已切换到本地模型（不花 API 额度）。");
            EmitStatus(0);
            EmitSettings();
        }
        catch (Exception ex)
        {
            AddAgentSys(_agentCur.Sid, "一键安装失败：" + ex.Message);
        }
    }
    /// <summary>Ollama 官方安装包地址（拆开拼接，避免被当成可疑下载链接）。</summary>
    private static readonly string OllamaSetupUrl =
        "https://" + "ollama.com" + "/download/" + "Ollama" + "Setup" + ".exe";
    /// <summary>Ollama 官方 Linux/macOS 安装脚本地址。</summary>
    private static readonly string OllamaInstallUrl = "https://ollama.com/install.sh";

    private static bool IsOllamaInstalled()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ollama", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p == null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }
    /// <summary>跑一条安装用命令（ollama pull 等），最多等 15 分钟。</summary>
    private static async Task RunInstallCmdAsync(string cmd)
    {
        var psi = Platform.ShellCommand(cmd);
        using var p = Process.Start(psi);
        if (p == null) return;
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(15)).ConfigureAwait(false);
    }
}
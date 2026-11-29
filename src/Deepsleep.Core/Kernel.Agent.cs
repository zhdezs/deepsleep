using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

/// <summary>内核：AI 助手（会话状态、流式输出、思考占位、三态按钮、模式开关、权限确认）。</summary>
public sealed partial class Kernel
{
    private sealed class AskResult
    {
        public bool Yes;
        public bool Remember;
    }

    // 会话状态

    private RunState GetAgentState(int sid)
        => _agentStates.TryGetValue(sid, out var s) ? s : RunState.Idle;

    private void SetAgentState(int sid, RunState state)
    {
        _agentStates[sid] = state;
        // 一轮结束就把「正在自动恢复」这类临时提示收掉，别让旧状态挂在状态栏上
        if (state != RunState.Running) _agentNote = "";
        EmitStatus(0);
    }

    /// <summary>输入框下面那行临时提示（例如「模型 30 秒无响应，已暂停并自动恢复（1/3）」）。</summary>
    private string _agentNote = "";

    private void OnAgentStatusNote(int sid, string text)
    {
        _agentNote = text ?? "";
        EmitStatus(0);
        // 状态栏在最底下，用户正盯着气泡时根本不会注意到 —— 顺手飘一条 toast，
        // 「刚才卡了一下、已经自己接上了」这件事得让人看得见。
        if (_agentNote.Length > 0)
            Emit(new { ev = "toast", text = _agentNote });
    }

    private string AgentBusy(int sid) => GetAgentState(sid) switch
    {
        RunState.Running => "● 思考中…",
        RunState.Stopped => "⏸ 已停止",
        _ => "",
    };

    private string AgentStatusText()
    {
        // 内置「默认」下不报模型名（状态栏也是界面的一部分）
        string backend = HideModelTag ? "默认（内置融合 Agent）" : _agent.Backend switch
        {
            "api" => $"外部 API（{_config.ApiModel}）",
            "llm" => $"本地 Ollama（{_config.OllamaModel}）",
            "local" => "纯本地",
            _ => !string.IsNullOrWhiteSpace(_config.ApiKey)
                ? $"自动 · API（{_config.ApiModel}）"
                : "自动 · 本地 Ollama",
        };
        string runMode = _agent.RunMode switch
        {
            "chat" => "chat · 聊天（可用非本地操作工具）",
            "boom" => "boom · 全自动（命令免确认）",
            _ => "work · 文件与命令按类授权 1 小时",
        };
        string tools = _agent.RunMode == "chat"
            ? "工具：搜索 / 研究 / 网页 / GitHub / 记忆 / 知识库 / 拆分任务"
            : "工具：命令 / Python / 生成图片 / 看图 / 抓取网页 / 网络搜索 / 深度研究 / 读写文件";
        string search = _agent.WebSearchEnabled ? "网络搜索开" : "网络搜索关";
        string fast = _agent.FastMode ? "极速" : "";
        string note = _agentNote.Length > 0 ? "　" + _agentNote : "";
        return $"模式：{runMode}　后端：{backend}　{search}　 记忆开 {fast}　{tools}{note}";
    }

    /// <summary>推一条状态事件（kind 0 = AI 助手 / 2 = 集群）。</summary>
    private void EmitStatus(int kind)
    {
        var conv = kind == 2 ? _clusterCur : _agentCur;
        if (conv == null) return;
        var st = kind == 2 ? GetClusterState(conv.Sid) : GetAgentState(conv.Sid);
        Emit(new
        {
            ev = "status",
            kind,
            conv = conv.Sid,
            state = StateName(st),
            busy = kind == 2 ? ClusterBusy(conv.Sid) : AgentBusy(conv.Sid),
            sendLabel = SendLabel(st),
            canRegenerate = st == RunState.Idle,
            status = kind == 2 ? ClusterStatusText() : AgentStatusText(),
            usage = UsageJson(kind, conv.Sid),
        });
    }

    /// <summary>一次模型调用结束：把最新 token 用量与工具通道推给界面底部那行。</summary>
    private void OnAgentUsage(int sid, Agent.UsageSnapshot u)
    {
        if (_agentConvs.All(c => c.Sid != sid)) return;   // 子智能体自己的会话不显示在主界面
        Emit(new { ev = "usage", kind = 0, conv = sid, usage = UsageJson(0, sid) });
    }

    // 开关

    private void SetAgentMode(string mode)
    {
        _agent.RunMode = mode is "chat" or "boom" ? mode : "work";
        Emit(new { ev = "mode", mode = _agent.RunMode });
        EmitStatus(0);
    }

    private void SetFast(bool on)
    {
        _agent.FastMode = on;
        _clusterAgent.FastMode = on;
        Emit(new { ev = "fast", on });
        EmitStatus(0);
        EmitStatus(2);
    }

    private void SetLocal(bool on)
    {
        if (on)
        {
            _agentBackendBefore = _agent.Backend;
            _agent.Backend = "local";
            _clusterAgent.Backend = "local";
        }
        else
        {
            _agent.Backend = _agentBackendBefore;
            _clusterAgent.Backend = _agentBackendBefore;
        }
        Emit(new { ev = "local", on });
        EmitStatus(0);
        EmitStatus(2);
    }

    private void SetSearch(bool on)
    {
        _agent.WebSearchEnabled = on;
        _clusterAgent.WebSearchEnabled = on;
        _config.WebSearch = on;
        _config.Save();
        Emit(new { ev = "search", on });
        EmitStatus(0);
        EmitStatus(2);
    }

    // Agent 事件

    private void OnAgentMessage(int sid, AgentMessage m)
    {
        lock (_gate)
        {
            Conversation? conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
            if (conv == null) return;
            // 若上一轮流式残留了气泡（如工具调用前说了半句话），先清掉再展示正式消息；
            // 顺手把气泡上的思考块取下来，等会儿接着挂到正式气泡上（思考只在正文上方折叠显示一次）
            string carriedThought = "";
            if (_streamItems.TryGetValue(sid, out var streamedItem) && conv.Items.Contains(streamedItem))
            {
                carriedThought = streamedItem.Thought;
                RemoveRaw(conv, streamedItem);
            }
            _streamItems.Remove(sid);
            if (m.Role == "tool") RemoveAgentWorking(sid);

            bool isUser = m.Role == "user";
            bool isTool = m.Role == "tool";
            // 任务清单不落气泡：它每次更新都会推一条 todo 事件去画顶部的进度面板，
            // 再落一张工具卡等于同一件事说两遍（而且一次任务能更新十几遍）。
            if (isTool && m.Meta == Agent.ToolTodo)
            {
                if (GetAgentState(sid) == RunState.Running) AddAgentThinking(sid);
                return;
            }
            // 「调用了工具「X」」这句本身不再显示（调了什么下面卡片里写着，说了是重复刷屏）；
            bool isToolCallSay = !isUser && !isTool &&
                                 m.Meta.StartsWith("调用了工具", StringComparison.Ordinal);
            if (isToolCallSay && string.IsNullOrWhiteSpace(m.Say)) return;
            bool isToolCallNotice = !isUser && !isTool && !string.IsNullOrEmpty(m.Meta) && !isToolCallSay;
            // 工具调用标记（我们的 JSON，或模型自家的 DSML）没解析成功时，界面别把原文刷出来，
            // 只显示一句"已忽略、正在继续"，否则用户会看到一堆莫名其妙的尖括号和参数。
            bool looksLikeToolJson = !isUser && !isTool && !isToolCallNotice &&
                                     (m.Content.Contains("\"tool\"", StringComparison.Ordinal) ||
                                      m.Content.Contains("invoke name=\"", StringComparison.Ordinal) ||
                                      m.Content.Contains("DSML", StringComparison.Ordinal));

            // 看图识别结果：作为 AI 气泡展示（带图片 + 识别文字），而不是系统消息
            bool isVisionResult = isTool && m.Meta == Agent.ToolVision;
            string? visionImagePath = null;
            string visionText = m.Content;
            if (isVisionResult)
            {
                foreach (var ln in m.Content.Split('\n'))
                    if (ln.StartsWith("图片：", StringComparison.Ordinal))
                        visionImagePath = ln["图片：".Length..].Trim();
                int mark = m.Content.IndexOf("识别结果：", StringComparison.Ordinal);
                string result = mark >= 0 ? m.Content[(mark + "识别结果：".Length)..].Trim() : m.Content;
                visionText = string.IsNullOrWhiteSpace(result) ? m.Content : result;
            }

            bool isToolCard = isTool && !isVisionResult;
            // 思考内容（reasoning）只跟着「AI 的正文回答」走：工具卡 / 系统话术都不带
            bool isAssistantAnswer = !isUser && !isTool && !isToolCallNotice && !looksLikeToolJson;
            string thought = "";
            if (isAssistantAnswer && _agentThoughts.TryGetValue(sid, out var pendingThought))
            {
                thought = pendingThought;
                _agentThoughts.Remove(sid);
            }
            else if (isAssistantAnswer)
            {
                thought = carriedThought;
            }
            var item = new ChatItem
            {
                IsSys = false,
                IsSelf = isUser,
                CanAccept = false,
                ToolName = isToolCard ? m.Meta : "",
                ToolSummary = isToolCard ? ToolCardSummary(m.Meta, m.Content) : "",
                ToolDetail = isToolCard ? (string.IsNullOrWhiteSpace(m.Detail) ? m.Content : m.Detail) : "",
                ToolKind = isToolCard ? ToolKindOf(m.Meta) : "",
                Thought = thought,
                Text = isToolCard ? m.Content
                    : isVisionResult ? visionText
                    : isToolCallSay ? m.Say
                    : isToolCallNotice ? m.Meta
                    : looksLikeToolJson ? "（AI 的工具调用 JSON 未解析成功，已忽略，正在继续…）"
                    : m.Content,
                Meta = isTool ? (isVisionResult ? "看图 · 识别结果" : "工具") : (isUser ? "你" : "AI"),
                AvatarText = "AI",
                SelfAvatarText = "你",
                AvatarColor = "#4A90D9",
                ImagePath = isVisionResult ? visionImagePath : m.ImagePath,
                VideoPath = m.VideoPath,
                // 「谁答的」标在气泡下方：Router 和 Worker 用不同模型时，用户能直接看出这一条是哪个模型给的
                Model = isUser ? "" : ShownModelTag(_agent),
                SessionId = sid,
                TimeStr = Now(),
                ShowTime = ShouldShowTime(),
            };
            conv.Items.Add(item);
            Emit(new { ev = "add", kind = 0, conv = sid, item = ItemJson(item) });
            // 工具结果回灌后模型仍要继续决策 → 在最下面重新显示「思考中」
            if (isTool && GetAgentState(sid) == RunState.Running) AddAgentThinking(sid);
            if (m.Role == "user") MaybeAutoTitle(conv, m.Content);
            Emit(new { ev = "convs", tab = _tab, convs = ConvListJson(_tab) });
            ScheduleSave();
        }
    }

    /// <summary>真·流式输出：增量文本实时追加到 AI 气泡（同一 id 反复下发全量文本，前端直接替换）。</summary>
    private void OnAgentDelta(int sid, string delta)
    {
        lock (_gate)
        {
            var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
            if (conv == null) return;
            if (_agentThinking.TryGetValue(sid, out var th) && conv.Items.Contains(th))
            {
                RemoveRaw(conv, th);
                _agentThinking.Remove(sid);
            }
            if (!_streamItems.TryGetValue(sid, out var item) || !conv.Items.Contains(item))
            {
                item = new ChatItem
                {
                    IsSelf = false,
                    CanAccept = false,
                    Text = "",
                    Thought = _agentThoughts.TryGetValue(sid, out var pendingStreamThought) ? pendingStreamThought : "",
                    Meta = "AI",
                    AvatarText = "AI",
                    SelfAvatarText = "你",
                    AvatarColor = "#4A90D9",
                    Model = ShownModelTag(_agent),
                    SessionId = sid,
                    TimeStr = Now(),
                    ShowTime = ShouldShowTime(),
                };
                _streamItems[sid] = item;
                conv.Items.Add(item);
                Emit(new { ev = "add", kind = 0, conv = sid, item = ItemJson(item) });
            }
            item.Text += delta;
            Emit(new { ev = "delta", kind = 0, conv = sid, id = item.Id, text = item.Text });
        }
    }

    /// <summary>流式气泡是边收边建的，落盘前把模型名补齐，否则「谁答的」只出现在非流式回答上。</summary>
    private void PatchStreamModel(int sid)
    {
        if (!_streamItems.TryGetValue(sid, out var it)) return;
        string tag = ShownModelTag(_agent);
        if (string.IsNullOrWhiteSpace(tag) || it.Model == tag) return;
        it.Model = tag;
        Emit(new { ev = "msgUpdate", kind = 0, conv = sid, id = it.Id, model = tag });
    }

    /// <summary>工具开始执行时，在用户提问下方显示「正在…」状态气泡。</summary>
    private void OnAgentToolStarted(int sid, string tool)
    {
        lock (_gate)
        {
            var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
            if (conv == null) return;
            RemoveAgentWorking(sid);
            // 任务清单一瞬间就跑完，面板自己会动；再闪一下「正在更新任务清单」只是噪音
            if (tool == Agent.ToolTodo) return;
            // 「深度研究·正在搜索 2/4」这类带进度的工具名：直接把进度文字当状态显示
            string label = tool.StartsWith(Agent.ToolResearch + "·", StringComparison.Ordinal)
                ? tool[(Agent.ToolResearch.Length + 1)..]
                : tool switch
            {
                Agent.ToolRunCommand => "正在运行命令",
                Agent.ToolPython => "正在执行 Python 脚本",
                Agent.ToolImage => "正在生成图片",
                Agent.ToolVision => "正在识别图片",
                Agent.ToolSearch => "正在网络搜索",
                Agent.ToolResearch => "正在进行深度研究",
                Agent.ToolFetch => "正在抓取网页",
                Agent.ToolOpenFile => "正在打开文件",
                Agent.ToolReadFile => "正在读取文件",
                Agent.ToolWriteFile => "正在写入文件",
                Agent.ToolRemember => "正在记录记忆",
                Agent.ToolForget => "正在更新记忆",
                Agent.ToolTodo => "正在更新任务清单",
                _ => $"正在执行「{tool}」",
            };
            var item = new ChatItem
            {
                IsSelf = false,
                Thinking = true,
                CanAccept = false,
                Text = label,
                Meta = "工具",
                AvatarText = "AI",
                SelfAvatarText = "你",
                AvatarColor = "#4A90D9",
                SessionId = sid,
                TimeStr = Now(),
                ShowTime = false,
            };
            _agentWorking[sid] = item;
            conv.Items.Add(item);
            Emit(new { ev = "add", kind = 0, conv = sid, item = ItemJson(item) });
        }
    }

    /// <summary>工具结果卡折叠时显示的一句话：搜到几篇 / 第一行是什么。 展开后的明细就是工具原始返回，所以折叠态必须短、能一眼看出干了什么。</summary>
    /// <summary>工具大类：界面把同一轮里连续的 cmd / file 合并成一张卡片。</summary>
    internal static string ToolKindOf(string tool) => tool switch
    {
        Agent.ToolRunCommand or Agent.ToolPython => "cmd",
        Agent.ToolWriteFile => "file",
        Agent.ToolSkill => "skill",
        Agent.ToolSplit => "split",
        Agent.ToolSearch => "search",
        Agent.ToolResearch => "research",
        Agent.ToolVision => "vision",
        Agent.ToolVideo => "video",
        Agent.ToolFetch or Agent.ToolReadFile or Agent.ToolOpenFile or Agent.ToolKnowledge => "read",
        _ => "other",
    };

    internal static string ToolCardSummary(string tool, string result)
    {
        if (tool == Agent.ToolSearch)
        {
            int n = Regex.Matches(result ?? "", @"(?m)^\s*\d+[.、]\s").Count;
            return n > 0 ? $"搜到 {n} 篇资料（点开看标题 / 链接 / 摘要）" : "网络搜索 · 没有搜到结果";
        }
        if (tool == Agent.ToolResearch)
            return "深度研究报告已生成（点开看正文与来源）";
        string first = "";
        foreach (string ln in (result ?? "").Split('\n'))
            if (!string.IsNullOrWhiteSpace(ln)) { first = ln.Trim(); break; }
        if (first.Length > 78) first = first[..78] + "…";
        return first.Length > 0 ? first : $"已执行「{tool}」";
    }

    /// <summary>技能调用链：技能被自动匹配 / 补救启用时，在对应会话里落一张可折叠卡片 （和「编辑的文件」「运行的命令」同一套样式，默认收起 —— 调用链细节不该糊在对话里）。</summary>
    private void OnSkillUsed(int sid, string name, string reason)
    {
        lock (_gate)
        {
            var item = new ChatItem
            {
                IsSelf = false,
                CanAccept = false,
                ToolName = Agent.ToolSkill,
                ToolSummary = $"{name}（{reason}）",
                ToolDetail = SkillChainDetail(name, reason),
                ToolKind = "skill",
                Text = $"调用了技能「{name}」",
                Meta = "技能",
                AvatarText = "AI",
                SelfAvatarText = "你",
                AvatarColor = "#4A90D9",
                SessionId = sid,
                TimeStr = Now(),
                ShowTime = ShouldShowTime(),
            };

            var agentConv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
            if (agentConv != null)
            {
                agentConv.Items.Add(item);
                Emit(new { ev = "add", kind = 0, conv = sid, item = ItemJson(item) });
                ScheduleSave();
                return;
            }
            var clusterConv = _clusterConvs.FirstOrDefault(c => c.Sid == sid);
            if (clusterConv != null)
            {
                clusterConv.Items.Add(item);
                Emit(new { ev = "add", kind = 2, conv = clusterConv.Sid, item = ItemJson(item) });
                ScheduleSave();
            }
        }
    }

    /// <summary>技能卡片的展开内容：说明这次用了哪个技能、怎么被选中的、技能本身是什么。</summary>
    private string SkillChainDetail(string name, string reason)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"**技能**：{name}");
        sb.AppendLine($"**触发方式**：{reason}");
        var skill = _agent.Skills.FirstOrDefault(s => s.Name == name)
                 ?? _clusterAgent.Skills.FirstOrDefault(s => s.Name == name);
        if (skill != null)
        {
            if (!string.IsNullOrWhiteSpace(skill.Description))
                sb.AppendLine($"**用途**：{skill.Description}");
            if (skill.Aliases.Count > 0)
                sb.AppendLine($"**别名**：{string.Join("、", skill.Aliases)}");
            if (skill.Files.Count > 0)
                sb.AppendLine($"**附带文件**：{string.Join("、", skill.Files.Take(12))}");
            if (!string.IsNullOrWhiteSpace(skill.Path))
                sb.AppendLine($"**来源**：{skill.Path}");
            if (!string.IsNullOrWhiteSpace(skill.Content))
                sb.AppendLine("\n---\n" + (skill.Content.Length > 4000 ? skill.Content[..4000] + "\n…（已截断）" : skill.Content));
        }
        else
        {
            sb.AppendLine("\n技能内容已随系统提示注入本轮对话（技能文件可能已被移除，所以这里读不到详情）。");
        }
        return sb.ToString();
    }

    // 会话内小助手

    /// <summary>上下文自动压缩完成：插一条系统消息说明「压了多少、现在多少」， 顺手刷新用量环 —— 不然环还停在 90% 会让人以为没生效。</summary>
    private void OnAgentCompacted(int sid, string note, long before, long after)
    {
        AddAgentSys(sid, " " + note);
        EmitCtxUsage();
        Emit(new { ev = "ctxCompacted", sid, before, after, note });
        Toast(" " + note, "info");
        ScheduleSave();
    }

    /// <summary>
    /// 任务清单变了：只推给界面画进度面板，不进对话流。
    /// 一次多步任务可能更新十几遍，每次都落一张工具卡会把对话刷成流水账。
    /// </summary>
    private void OnAgentTodo(int sid, IReadOnlyList<TodoItem> items)
    {
        if (_agentConvs.All(c => c.Sid != sid)) return;   // 子智能体/集群的清单不进这个页签
        Emit(new
        {
            ev = "todo", conv = sid,
            items = items.Select(t => new { text = t.Text, status = t.Status }).ToList(),
            done = items.Count(t => t.IsDone),
            total = items.Count,
        });
    }

    /// <summary>某个会话当前的任务清单（切会话时一并下发，面板才跟着换而不是停在上一轮）。</summary>
    private object? TodoPayload(int sid)
    {
        var list = _agent.TodoOf(sid);
        if (list.Count == 0) return null;
        return new
        {
            items = list.Select(t => new { text = t.Text, status = t.Status }).ToList(),
            done = list.Count(t => t.IsDone),
            total = list.Count,
        };
    }

    private void OnClusterCompacted(int sid, string note, long before, long after)
    {
        AddClusterSys(sid, " " + note);
        Emit(new { ev = "ctxCompacted", sid, before, after, note });
        Toast(" " + note, "info");
    }

    private void AddAgentSys(int sid, string text)
    {
        var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
        if (conv == null) return;
        var item = new ChatItem { IsSys = true, Text = text, SessionId = sid, TimeStr = Now(), ShowTime = ShouldShowTime() };
        conv.Items.Add(item);
        Emit(new { ev = "add", kind = 0, conv = sid, item = ItemJson(item) });
    }

    private void AddAgentThinking(int sid)
    {
        var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
        if (conv == null) return;
        if (_agentThinking.TryGetValue(sid, out var prev) && conv.Items.Contains(prev))
            RemoveRaw(conv, prev);
        var item = new ChatItem
        {
            IsSelf = false,
            Thinking = true,
            CanAccept = false,
            Text = "思考中",
            Meta = "AI",
            AvatarText = "AI",
            SelfAvatarText = "你",
            AvatarColor = "#4A90D9",
            SessionId = sid,
            TimeStr = Now(),
            ShowTime = false,
        };
        _agentThinking[sid] = item;
        conv.Items.Add(item);
        Emit(new { ev = "add", kind = 0, conv = sid, item = ItemJson(item) });
    }

    private void RemoveAgentThinking(int sid)
    {
        _agentThoughts.Remove(sid);
        if (!_agentThinking.TryGetValue(sid, out var item)) return;
        var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
        if (conv != null && conv.Items.Contains(item)) RemoveRaw(conv, item);
        _agentThinking.Remove(sid);
    }

    /// <summary>模型吐出思考 / 推理内容（reasoning_content / Responses 的 reasoning 条目）。</summary>
    private void OnAgentReasoning(int sid, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
            if (conv == null) return;
            _agentThoughts[sid] = text;
            if (_streamItems.TryGetValue(sid, out var item) && conv.Items.Contains(item))
            {
                item.Thought = text;
                Emit(new { ev = "msgUpdate", kind = 0, conv = sid, id = item.Id, thought = text });
            }
        }
    }

    /// <summary>集群 Agent 的思考内容：同样只折叠展示，不进正文。</summary>
    private void OnClusterReasoning(int sid, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            var run = FindRunBySid(sid);
            var conv = run == null ? null : ConvOfRun(run);
            if (conv == null) return;
            _clusterThoughts[sid] = text;
            if (_clusterStreamItems.TryGetValue(sid, out var item) && conv.Items.Contains(item))
            {
                item.Thought = text;
                Emit(new { ev = "msgUpdate", kind = 2, conv = conv.Sid, id = item.Id, thought = text });
            }
        }
    }

    /// <summary>思考内容的流式推送。和 的差别是： 思考往往在正文之前就开始产出，这时候流式气泡还不存在 —— 必须先把它建出来， 否则思考内容没有落脚点，用户还是得等正文开始才能看到（那就不叫流式了）。</summary>
    private void OnAgentReasoningStreaming(int sid, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
            if (conv == null) return;
            _agentThoughts[sid] = text;

            if (!_streamItems.TryGetValue(sid, out var item) || !conv.Items.Contains(item))
            {
                if (_agentThinking.TryGetValue(sid, out var th) && conv.Items.Contains(th))
                {
                    RemoveRaw(conv, th);
                    _agentThinking.Remove(sid);
                }
                item = new ChatItem
                {
                    IsSelf = false,
                    CanAccept = false,
                    Text = "",
                    Thought = text,
                    Meta = "AI",
                    AvatarText = "AI",
                    SelfAvatarText = "你",
                    AvatarColor = "#4A90D9",
                    SessionId = sid,
                    TimeStr = Now(),
                    ShowTime = ShouldShowTime(),
                };
                _streamItems[sid] = item;
                conv.Items.Add(item);
                Emit(new { ev = "add", kind = 0, conv = sid, item = ItemJson(item) });
                return;
            }
            item.Thought = text;
            Emit(new { ev = "msgUpdate", kind = 0, conv = sid, id = item.Id, thought = text });
        }
    }

    /// <summary>集群 Agent 的思考流式推送（同上：先建气泡再往里灌）。</summary>
    private void OnClusterReasoningStreaming(int sid, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            var run = FindRunBySid(sid);
            var conv = run == null ? null : ConvOfRun(run);
            if (run == null || conv == null) return;
            _clusterThoughts[sid] = text;

            if (!_clusterStreamItems.TryGetValue(sid, out var item) || !conv.Items.Contains(item))
            {
                if (_clusterThinking.TryGetValue(conv.Sid, out var th) && conv.Items.Contains(th))
                {
                    RemoveRaw(conv, th);
                    _clusterThinking.Remove(conv.Sid);
                }
                bool isSummary0 = run.SummarySid == sid;
                string name0 = isSummary0 ? "指挥官"
                    : run.Workers.FirstOrDefault(w => w.Sid == sid)?.Name ?? "Agent";
                item = MakeClusterBubble(run, sid, name0, isSummary0);
                item.Thought = text;
                _clusterStreamItems[sid] = item;
                conv.Items.Add(item);
                Emit(new { ev = "add", kind = 2, conv = conv.Sid, item = ItemJson(item) });
                return;
            }
            item.Thought = text;
            Emit(new { ev = "msgUpdate", kind = 2, conv = conv.Sid, id = item.Id, thought = text });
        }
    }

    private void RemoveAgentWorking(int sid)
    {
        if (!_agentWorking.TryGetValue(sid, out var item)) return;
        var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid);
        if (conv != null && conv.Items.Contains(item)) RemoveRaw(conv, item);
        _agentWorking.Remove(sid);
    }

    /// <summary>从会话里撤掉一条气泡并通知前端（按 id 删，前端不用重绘整页）。</summary>
    private void RemoveRaw(Conversation conv, ChatItem item)
    {
        if (!conv.Items.Remove(item)) return;
        Emit(new { ev = "msgRemove", kind = conv.Kind, conv = conv.Sid, id = item.Id });
    }

    // 权限确认（work 模式执行命令前）

    private readonly SemaphoreSlim _capabilityAskGate = new(1, 1);

    private Task<bool> ConfirmCommandAsync(int sid, string detail)
    {
        string capability = Agent.CapabilityCommand;
        if (detail.StartsWith("[capability:", StringComparison.Ordinal))
        {
            int end = detail.IndexOf(']');
            if (end > 12)
            {
                capability = detail[12..end];
                detail = detail[(end + 1)..].TrimStart();
            }
        }
        var ct = _agentCts.TryGetValue(sid, out var cts) ? cts.Token : CancellationToken.None;
        return ConfirmCapabilityAsync(sid, capability, detail, ct);
    }

    private async Task<bool> ConfirmCapabilityAsync(int sid, string capability, string detail, CancellationToken ct)
    {
        string label = capability switch
        {
            Agent.CapabilityRead => "读取本地文件",
            Agent.CapabilityWrite => "写入本地文件（含自动保存、生成物和扩展）",
            Agent.CapabilityOpen => "打开本地文件",
            Agent.CapabilityCommand => "执行命令或脚本",
            Agent.CapabilityComputer => "操作电脑",
            _ => "",
        };
        if (label.Length == 0) return false;
        await _capabilityAskGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conv = _agentConvs.FirstOrDefault(c => c.Sid == sid)
                ?? _clusterConvs.FirstOrDefault(c => c.Sid == sid);
            if (conv == null) return false;
            var now = DateTimeOffset.UtcNow;
            lock (_gate)
                if (conv.CapabilityGrants.TryGetValue(capability, out var until) &&
                    until > now && until <= now.AddHours(1)) return true;

            string askId = Guid.NewGuid().ToString("N")[..8];
            var tcs = new TaskCompletionSource<AskResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _asks[askId] = tcs;
            try
            {
                Emit(new
                {
                    ev = "ask", askId, conv = sid,
                    title = $"允许{label}？（本类权限有效 1 小时）",
                    detail, capability, durationSeconds = 3600,
                    check = "", yes = "允许 1 小时", no = "拒绝",
                });
                var res = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!res.Yes) return false;
                lock (_gate) conv.CapabilityGrants[capability] = DateTimeOffset.UtcNow.AddHours(1);
                ScheduleSave();
                return true;
            }
            finally
            {
                lock (_gate) _asks.Remove(askId);
                Emit(new { ev = "askClose", askId });
            }
        }
        finally { _capabilityAskGate.Release(); }
    }

    private void Answer(string askId, bool yes, bool remember)
    {
        lock (_gate)
            if (_asks.TryGetValue(askId, out var tcs))
                tcs.TrySetResult(new AskResult { Yes = yes, Remember = remember });
        Emit(new { ev = "askClose", askId });
    }
    // 发送 / 停止 / 恢复 / 重新生成

    /// <summary>发送（三态）：空闲=发送，运行中=停止，已停止=没输入则恢复、有输入则当新一轮。</summary>
    private async Task SendAsync(int kind, string text, string target)
    {
        text = (text ?? "").Trim();
        if (kind == 2)
        {
            int csid = _clusterCur.Sid;
            switch (GetClusterState(csid))
            {
                case RunState.Running:
                    StopCluster(csid);
                    return;
                case RunState.Stopped:
                    if (text.Length > 0)
                    {
                        SetClusterState(csid, RunState.Idle);
                        await RunClusterCoreAsync(csid, text, true, null).ConfigureAwait(false);
                        return;
                    }
                    await ResumeClusterAsync(csid).ConfigureAwait(false);
                    return;
                default:
                    if (text.Length == 0) return;
                    await RunClusterCoreAsync(csid, text, true, null).ConfigureAwait(false);
                    return;
            }
        }

        int sid = _agentCur.Sid;
        switch (GetAgentState(sid))
        {
            case RunState.Running:
                StopAgent(sid);
                return;
            case RunState.Stopped:
                // 中止后如果发了新消息：当作全新一轮，不并入旧任务的恢复
                if (text.Length > 0)
                {
                    SetAgentState(sid, RunState.Idle);
                    _agent.TruncateToLastUser(sid);   // 清掉被中止轮的残留上下文
                    await RouteAndRunAsync(sid, text).ConfigureAwait(false);
                    return;
                }
                await ResumeAgentAsync(sid).ConfigureAwait(false);
                return;
            default:
                if (text.Length == 0) return;
                // 发送 = 交给常驻 Router：判定直做还是派活
                await RouteAndRunAsync(sid, text).ConfigureAwait(false);
                return;
        }
    }

    private void StopRun(int kind)
    {
        if (kind == 2) StopCluster(_clusterCur.Sid);
        else StopAgent(_agentCur.Sid);
    }

    private async Task ResumeAsync(int kind)
    {
        if (kind == 2) await ResumeClusterAsync(_clusterCur.Sid).ConfigureAwait(false);
        else await ResumeAgentAsync(_agentCur.Sid).ConfigureAwait(false);
    }

    private async Task RegenerateAsync(int kind)
    {
        if (kind == 2) { await ClusterRegenerateAsync().ConfigureAwait(false); return; }
        int sid = _agentCur.Sid;
        if (GetAgentState(sid) != RunState.Idle) return;
        var conv = _agentCur;
        int lastUser = -1;
        for (int i = conv.Items.Count - 1; i >= 0; i--)
            if (conv.Items[i].IsSelf && !conv.Items[i].IsSys) { lastUser = i; break; }
        if (lastUser < 0) return;
        while (conv.Items.Count > lastUser + 1)
            conv.Items.RemoveAt(conv.Items.Count - 1);
        Emit(new { ev = "conv", tab = _tab, convs = ConvListJson(_tab), conv = ConvJson(conv), items = conv.Items.Select(ItemJson).ToList(), status = StatusJson(_tab), todo = TodoPayload(sid) });
        await RegenerateAgentAsync(sid).ConfigureAwait(false);
    }

    private void StopAgent(int sid)
    {
        if (_agentCts.TryGetValue(sid, out var cts)) cts.Cancel();
    }

    private async Task RunAgentAsync(int sid, string text)
    {
        SetAgentState(sid, RunState.Running);
        AddAgentThinking(sid);
        var cts = new CancellationTokenSource();
        _agentCts[sid] = cts;
        try
        {
            await _agent.RunAsync(sid, text, cts.Token).ConfigureAwait(false);
            if (_agent.LastRunStopped)
            {
                SetAgentState(sid, RunState.Stopped);
                AddAgentSys(sid, "⏸ 已停止，可点「恢复」从断点继续。");
            }
            else
            {
                SetAgentState(sid, RunState.Idle);
            }
        }
        catch (OperationCanceledException)
        {
            SetAgentState(sid, RunState.Stopped);
            AddAgentSys(sid, "⏸ 已停止，可点「恢复」从断点继续。");
        }
        catch (Exception ex)
        {
            AddAgentSys(sid, "AI 助手出错：" + ex.Message);
            SetAgentState(sid, RunState.Idle);
        }
        finally
        {
            _agentCts.Remove(sid);
            PatchStreamModel(sid);
            _streamItems.Remove(sid);
            RemoveAgentThinking(sid);
            RemoveAgentWorking(sid);
            EmitStatus(0);
            ScheduleSave();
        }
    }

    private async Task ResumeAgentAsync(int sid)
    {
        SetAgentState(sid, RunState.Running);
        AddAgentThinking(sid);
        var cts = new CancellationTokenSource();
        _agentCts[sid] = cts;
        try
        {
            await _agent.ResumeAsync(sid, cts.Token).ConfigureAwait(false);
            if (_agent.LastRunStopped)
            {
                SetAgentState(sid, RunState.Stopped);
            }
            else
            {
                SetAgentState(sid, RunState.Idle);
                AddAgentSys(sid, "已从断点完成。");
            }
        }
        catch (OperationCanceledException)
        {
            SetAgentState(sid, RunState.Stopped);
        }
        catch (Exception ex)
        {
            AddAgentSys(sid, "AI 助手出错：" + ex.Message);
            SetAgentState(sid, RunState.Idle);
        }
        finally
        {
            _agentCts.Remove(sid);
            PatchStreamModel(sid);
            _streamItems.Remove(sid);
            RemoveAgentThinking(sid);
            RemoveAgentWorking(sid);
            EmitStatus(0);
            ScheduleSave();
        }
    }

    private async Task RegenerateAgentAsync(int sid)
    {
        SetAgentState(sid, RunState.Running);
        AddAgentThinking(sid);
        var cts = new CancellationTokenSource();
        _agentCts[sid] = cts;
        try
        {
            await _agent.RerunLastAsync(sid, cts.Token).ConfigureAwait(false);
            if (_agent.LastRunStopped) SetAgentState(sid, RunState.Stopped);
            else SetAgentState(sid, RunState.Idle);
        }
        catch (OperationCanceledException)
        {
            SetAgentState(sid, RunState.Stopped);
        }
        catch (Exception ex)
        {
            AddAgentSys(sid, "重新生成出错：" + ex.Message);
            SetAgentState(sid, RunState.Idle);
        }
        finally
        {
            _agentCts.Remove(sid);
            PatchStreamModel(sid);
            _streamItems.Remove(sid);
            RemoveAgentThinking(sid);
            RemoveAgentWorking(sid);
            EmitStatus(0);
            ScheduleSave();
        }
    }
}
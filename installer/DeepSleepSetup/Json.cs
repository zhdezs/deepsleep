using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DeepSleepSetup;

/// <summary>
/// 极简 JSON 解析器（只为了读发布清单，不引第三方包、也不引 System.Text.Json）。
///
/// 为什么要自己写：net48 上没有 System.Text.Json；引 Newtonsoft 会多出一个 dll，
/// 安装器就不能是"单 exe 几百 KB"了。这里的输入只有几百字节的清单，够用就行。
///
/// 支持的返回类型：Dictionary&lt;string,object&gt; / List&lt;object&gt; / string / double / bool / null。
/// </summary>
internal static class Json
{
    public static object? Parse(string text)
    {
        int i = 0;
        SkipWs(text, ref i);
        var v = ParseValue(text, ref i);
        return v;
    }

    /// <summary>安全取顶层对象。解析失败一律返回 null，调用方当"没拿到清单"处理。</summary>
    public static Dictionary<string, object>? ParseObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return Parse(text!) as Dictionary<string, object>; }
        catch { return null; }
    }

    /// <summary>取字符串字段；没有 / 类型不对都返回 null。</summary>
    public static string? Str(Dictionary<string, object>? obj, string key)
        => obj != null && obj.TryGetValue(key, out var v) && v is string s ? s : null;

    /// <summary>取数字字段（JSON 数字统一是 double）；没有就返回 0。</summary>
    public static long Num(Dictionary<string, object>? obj, string key)
    {
        if (obj == null || !obj.TryGetValue(key, out var v)) return 0;
        if (v is double d) return (long)d;
        if (v is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)) return n;
        return 0;
    }

    /// <summary>取对象字段。</summary>
    public static Dictionary<string, object>? Obj(Dictionary<string, object>? obj, string key)
        => obj != null && obj.TryGetValue(key, out var v) ? v as Dictionary<string, object> : null;

    /// <summary>取数组字段。</summary>
    public static List<object>? Arr(Dictionary<string, object>? obj, string key)
        => obj != null && obj.TryGetValue(key, out var v) ? v as List<object> : null;

    // ---- 递归下降 ----

    private static void SkipWs(string s, ref int i)
    {
        while (i < s.Length)
        {
            char c = s[i];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') { i++; continue; }
            break;
        }
    }

    private static object? ParseValue(string s, ref int i)
    {
        SkipWs(s, ref i);
        if (i >= s.Length) throw new FormatException("JSON 意外结束");
        char c = s[i];
        switch (c)
        {
            case '{': return ParseObj(s, ref i);
            case '[': return ParseArr(s, ref i);
            case '"': return ParseStr(s, ref i);
            case 't': Expect(s, ref i, "true"); return true;
            case 'f': Expect(s, ref i, "false"); return false;
            case 'n': Expect(s, ref i, "null"); return null;
            default: return ParseNum(s, ref i);
        }
    }

    private static void Expect(string s, ref int i, string word)
    {
        if (i + word.Length > s.Length || string.CompareOrdinal(s, i, word, 0, word.Length) != 0)
            throw new FormatException("JSON 字面量不匹配：" + word);
        i += word.Length;
    }

    private static Dictionary<string, object> ParseObj(string s, ref int i)
    {
        var map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        i++; // {
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == '}') { i++; return map; }
        while (i < s.Length)
        {
            SkipWs(s, ref i);
            string key = ParseStr(s, ref i);
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != ':') throw new FormatException("JSON 缺冒号");
            i++;
            map[key] = ParseValue(s, ref i)!;
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ',') { i++; continue; }
            if (i < s.Length && s[i] == '}') { i++; return map; }
            throw new FormatException("JSON 对象格式错误");
        }
        throw new FormatException("JSON 对象未闭合");
    }

    private static List<object> ParseArr(string s, ref int i)
    {
        var list = new List<object>();
        i++; // [
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == ']') { i++; return list; }
        while (i < s.Length)
        {
            list.Add(ParseValue(s, ref i)!);
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ',') { i++; continue; }
            if (i < s.Length && s[i] == ']') { i++; return list; }
            throw new FormatException("JSON 数组格式错误");
        }
        throw new FormatException("JSON 数组未闭合");
    }

    private static string ParseStr(string s, ref int i)
    {
        if (i >= s.Length || s[i] != '"') throw new FormatException("JSON 缺字符串");
        i++;
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            char c = s[i++];
            if (c == '"') return sb.ToString();
            if (c != '\\') { sb.Append(c); continue; }
            if (i >= s.Length) break;
            char e = s[i++];
            switch (e)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (i + 4 <= s.Length)
                    {
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                    }
                    break;
                default: throw new FormatException("JSON 转义不支持：\\" + e);
            }
        }
        throw new FormatException("JSON 字符串未闭合");
    }

    private static double ParseNum(string s, ref int i)
    {
        int start = i;
        while (i < s.Length)
        {
            char c = s[i];
            if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') { i++; continue; }
            break;
        }
        if (i == start) throw new FormatException("JSON 缺数字");
        return double.Parse(s.Substring(start, i - start), CultureInfo.InvariantCulture);
    }
}

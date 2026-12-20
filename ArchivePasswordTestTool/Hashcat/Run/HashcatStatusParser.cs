using System.Text.Json;
using System.Text.Json.Serialization;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool.Hashcat
{
    /// <summary>
    /// hashcat stdout 状态行解析：只认 <c>--status-json</c> 输出的 JSON 行，
    /// 其余日志原样交给诊断队列；不解析人类可读状态屏。
    /// </summary>
    internal static class HashcatStatusParser
    {
        /// <summary>
        /// 尝试把一行 stdout 解析成状态快照。非 JSON 行（初始化日志、设备警告）返回 <see langword="false"/>。
        /// <para>
        /// 解析失败不能影响运行：hashcat 在 JSON 之外还会打印多行诊断信息，
        /// 一次反序列化失败只意味着「这一行不是状态块」。
        /// </para>
        /// </summary>
        internal static bool TryParseStatusJson(string line, out HashcatStatusSnapshot snapshot)
        {
            snapshot = null!;

            string trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] != '{')
            {
                return false;
            }

            try
            {
                if (JsonSerializer.Deserialize(trimmed, HashcatStatusJsonContext.Default.HashcatStatusSnapshot) is not { } parsed)
                {
                    return false;
                }

                snapshot = parsed;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 把 hashcat 的 stdout 状态行翻译成进度与诊断。
    /// <para>
    /// <b>只认 <c>--status-json</c> 输出</b>：日常日志与 JSON 混在同一条流里，
    /// 因此只对以 <c>{</c> 开头的行尝试反序列化，其余行原样丢进诊断队列。
    /// 不解析人类可读的状态屏——那是给人看的，字段名、顺序与列宽都随版本变化。
    /// </para>
    /// </summary>
    internal sealed class HashcatStatusAccumulator(Queue<string> diagnostics, Action<HashcatProgress>? onProgress)
    {
        /// <summary>失败时保留的最后诊断行数（只留尾部，避免大字典跑满内存）</summary>
        private const int MaxDiagnostics = 20;

        /// <summary>调试用：把每个状态 JSON 原样追写到该文件（未设则不写）。</summary>
        private static readonly string? TracePath = Environment.GetEnvironmentVariable("APTT_HASHCAT_STATUS_LOG");

        private string lastError = Resources.HashcatNoOutput;

        public void Feed(string line)
        {
            if (HashcatStatusParser.TryParseStatusJson(line, out HashcatStatusSnapshot snapshot))
            {
                Trace(line);

                // progress 是 [已尝试, 总数]；总数无效时宁可不上报进度，也不上报一个错的比例
                if (snapshot.Progress is [long done, long total] && total > 0)
                {
                    onProgress?.Invoke(new HashcatProgress
                    {
                        Done = done,
                        Total = total,
                        SpeedPerSecond = snapshot.Devices?.Sum(device => device.Speed) ?? 0,
                    });
                }

                return;
            }

            Enqueue(line);
        }

        public void FeedError(string line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                lastError = line.Trim();
            }

            Enqueue("stderr: " + line);
        }

        public string LastError() => lastError;

        private static void Trace(string line)
        {
            if (TracePath is null)
            {
                return;
            }

            try
            {
                File.AppendAllText(TracePath, line + Environment.NewLine);
            }
            catch (Exception)
            {
                // 诊断输出失败不影响运行
            }
        }

        private void Enqueue(string line)
        {
            diagnostics.Enqueue(line);
            while (diagnostics.Count > MaxDiagnostics)
            {
                _ = diagnostics.Dequeue();
            }
        }
    }

    /// <summary>
    /// hashcat <c>--status-json</c> 的形状（只保留用到的字段）。
    /// <para>
    /// 实测字段：<c>status</c>（5 = 已穷尽、6 = 已破解）、<c>progress</c>（<c>[已尝试, 总数]</c>）、
    /// <c>devices[].speed</c>（每设备候选/秒）。其余字段（guess、时间戳、温度）对我们无用，不声明。
    /// </para>
    /// </summary>
    internal sealed class HashcatStatusSnapshot
    {
        /// <summary>会话状态码：5 = 已穷尽，6 = 已破解</summary>
        [JsonPropertyName("status")]
        public int Status { get; set; }

        /// <summary><c>[已尝试, 总数]</c></summary>
        [JsonPropertyName("progress")]
        public long[]? Progress { get; set; }

        /// <summary>参与运算的设备</summary>
        [JsonPropertyName("devices")]
        public List<HashcatStatusDevice>? Devices { get; set; }
    }

    /// <summary>单台设备的状态</summary>
    internal sealed class HashcatStatusDevice
    {
        /// <summary>该设备的候选速度（候选/秒）</summary>
        [JsonPropertyName("speed")]
        public long Speed { get; set; }
    }

    /// <summary>
    /// 状态 JSON 的源生成上下文。
    /// <para>
    /// 必须源生成：本程序以 Native AOT 发布，裁剪后基于反射的 <c>JsonSerializer</c> 不可用。
    /// </para>
    /// </summary>
    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(HashcatStatusSnapshot))]
    internal partial class HashcatStatusJsonContext : JsonSerializerContext
    {
    }
}
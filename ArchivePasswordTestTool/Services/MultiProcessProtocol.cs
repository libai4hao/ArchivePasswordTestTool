using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 多进程 worker 行式协议的线格式契约：握手/控制标记、批与回复 JSON、错误解析。
    /// 主进程（<see cref="MultiProcess"/>）与工作进程（<see cref="MultiProcessWorker"/>）只通过这里定义的
    /// 标记与 DTO 通信，修改字段名或标记值等于破坏跨版本兼容。
    /// </summary>
    internal static class MultiProcessProtocol
    {
        internal const string ReadyMarker = "READY";
        internal const string StopMarker = "STOP";
        internal const string QuitMarker = "QUIT";

        internal static void WriteReply(WorkerBatchReply reply)
        {
            var output = Console.Out;
            output.WriteLine(JsonSerializer.Serialize(reply, WorkerJsonContext.Default.WorkerBatchReply));
            output.Flush();
        }

        internal static string ParseWorkerError(string? line, string stderrDiagnostics)
        {
            if (line is null)
            {
                return stderrDiagnostics.Length > 0 ? stderrDiagnostics : "工作进程已退出";
            }

            try
            {
                var reply = JsonSerializer.Deserialize(line, WorkerJsonContext.Default.WorkerBatchReply);
                if (reply?.Error is not null)
                {
                    return reply.Error;
                }
            }
            catch (JsonException)
            {
            }

            return line;
        }
    }

    /// <summary>工作进程对一批密码的回复（JSON，行式）</summary>
    internal sealed class WorkerBatchReply
    {
        public int Tested { get; set; }

        public string? Found { get; set; }

        public string? Error { get; set; }
    }

    /// <summary>
    /// Json 源生成：管道协议序列化不依赖反射，IL 裁剪后可用
    /// （反射式 JsonSerializer 在裁剪后默认被禁用，已实测报
    /// JsonSerializerIsReflectionDisabled）
    /// </summary>
    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(List<string>))]
    [JsonSerializable(typeof(WorkerBatchReply))]
    [JsonSerializable(typeof(FailureRecord))]
    internal partial class WorkerJsonContext : JsonSerializerContext
    {
    }
}
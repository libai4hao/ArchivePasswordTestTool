using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 多进程 worker 行式协议的线格式契约：标记、批/回复 JSON 字段名与错误解析。
/// 主进程与工作进程是同一可执行文件的不同角色，协议字段或标记改名会破坏兼容，
/// 因此用测试把它们钉死。
/// </summary>
public sealed class MultiProcessProtocolTests
{
    [Fact]
    public void ControlMarkersAreStable()
    {
        Assert.Equal("READY", MultiProcessProtocol.ReadyMarker);
        Assert.Equal("STOP", MultiProcessProtocol.StopMarker);
        Assert.Equal("QUIT", MultiProcessProtocol.QuitMarker);
        Assert.Equal("-Worker", MultiProcess.WorkerFlag);
    }

    [Fact]
    public void BatchWireFormatIsStableJsonArray()
    {
        var batch = new List<string> { "alpha", "beta" };
        string json = JsonSerializer.Serialize(batch, WorkerJsonContext.Default.ListString);

        Assert.Equal("[\"alpha\",\"beta\"]", json);

        List<string>? roundTrip = JsonSerializer.Deserialize(json, WorkerJsonContext.Default.ListString);
        Assert.Equal(batch, roundTrip);

        // 非 ASCII 密码可能被默认编码器转义，但反序列化必须还原为原文
        var unicode = new List<string> { "中文密码" };
        string unicodeJson = JsonSerializer.Serialize(unicode, WorkerJsonContext.Default.ListString);
        Assert.Equal(unicode, JsonSerializer.Deserialize(unicodeJson, WorkerJsonContext.Default.ListString));
    }

    [Fact]
    public void ReplyWireFormatPinsPropertyNames()
    {
        string foundJson = JsonSerializer.Serialize(
            new WorkerBatchReply { Tested = 3, Found = "p@ss" },
            WorkerJsonContext.Default.WorkerBatchReply);
        Assert.Equal("{\"Tested\":3,\"Found\":\"p@ss\",\"Error\":null}", foundJson);

        string errorJson = JsonSerializer.Serialize(
            new WorkerBatchReply { Error = "boom" },
            WorkerJsonContext.Default.WorkerBatchReply);
        Assert.Equal("{\"Tested\":0,\"Found\":null,\"Error\":\"boom\"}", errorJson);
    }

    [Fact]
    public void ReplyDeserializesMissingFieldsAsDefaults()
    {
        WorkerBatchReply? tested = JsonSerializer.Deserialize(
            "{\"Tested\":2}", WorkerJsonContext.Default.WorkerBatchReply);
        Assert.NotNull(tested);
        Assert.Equal(2, tested!.Tested);
        Assert.Null(tested.Found);
        Assert.Null(tested.Error);
    }

    [Fact]
    public void ParseWorkerErrorPrefersStructuredErrorThenRawLineThenStderr()
    {
        Assert.Equal("bad lib", MultiProcessProtocol.ParseWorkerError(
            "{\"Tested\":0,\"Found\":null,\"Error\":\"bad lib\"}", "stderr tail"));
        Assert.Equal("not-json", MultiProcessProtocol.ParseWorkerError("not-json", "stderr tail"));
        Assert.Equal("stderr tail", MultiProcessProtocol.ParseWorkerError(null, "stderr tail"));
        Assert.Equal("工作进程已退出", MultiProcessProtocol.ParseWorkerError(null, string.Empty));
    }
}
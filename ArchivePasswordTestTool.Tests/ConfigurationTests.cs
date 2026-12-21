namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 配置口径守卫（M9）：环境变量外部契约名、基础类型化解析语义、默认在线服务端点。
/// 这些取值被 README、在线共享服务文档与外部脚本依赖，改名或改语义前必须显式更新契约。
/// </summary>
public sealed class ConfigurationTests
{
    [Fact]
    public void EnvironmentVariableNamesMatchExternalContract()
    {
        Assert.Equal("APTT_EFFORT", AppEnvironment.EffortVariable);
        Assert.Equal("APTT_FORCE_EMBEDDED_7Z", AppEnvironment.ForceEmbeddedSevenZipVariable);
        Assert.Equal("APTT_GPU", AppEnvironment.GpuVariable);
        Assert.Equal("APTT_EXTRACT", AppEnvironment.ExtractVariable);
        Assert.Equal("APTT_NO_FAST_FILTER", AppEnvironment.NoFastFilterVariable);
        Assert.Equal("APTT_GPU_MIN", AppEnvironment.GpuMinVariable);
        Assert.Equal("APTT_WORKERS", AppEnvironment.WorkersVariable);
        Assert.Equal("APTT_PARALLELISM", AppEnvironment.ParallelismVariable);
        Assert.Equal("APTT_NO_UPGRADE_CHECK", AppEnvironment.NoUpgradeCheckVariable);
        Assert.Equal("APTT_HASHCAT_CACHE", AppEnvironment.HashcatCacheVariable);
        Assert.Equal("APTT_HASHCAT_STATUS_LOG", AppEnvironment.HashcatStatusLogVariable);
        Assert.Equal("APTT_TRACE", AppEnvironment.TraceVariable);
        Assert.Equal("APTT_GITHUB_TOKEN", AppEnvironment.GitHubTokenVariable);
        Assert.Equal("GITHUB_TOKEN", AppEnvironment.FallbackGitHubTokenVariable);
        Assert.Equal("CI", AppEnvironment.ContinuousIntegrationVariable);
    }

    [Fact]
    public void TypedParsingPreservesExistingSemantics()
    {
        string name = "APTT_CONFIG_TEST_PROBE_" + Environment.ProcessId;
        try
        {
            Environment.SetEnvironmentVariable(name, "8");
            Assert.Equal(8, AppEnvironment.PositiveInt(name));
            Assert.Equal(8, AppEnvironment.NonNegativeInt(name));
            Assert.False(AppEnvironment.IsSetToOne(name));

            Environment.SetEnvironmentVariable(name, "0");
            Assert.Null(AppEnvironment.PositiveInt(name));
            Assert.Equal(0, AppEnvironment.NonNegativeInt(name));
            Assert.False(AppEnvironment.IsSetToOne(name));

            Environment.SetEnvironmentVariable(name, "-4");
            Assert.Null(AppEnvironment.PositiveInt(name));
            Assert.Null(AppEnvironment.NonNegativeInt(name));

            Environment.SetEnvironmentVariable(name, "abc");
            Assert.Null(AppEnvironment.PositiveInt(name));
            Assert.Null(AppEnvironment.NonNegativeInt(name));

            Environment.SetEnvironmentVariable(name, "1");
            Assert.Equal(1, AppEnvironment.PositiveInt(name));
            Assert.Equal(1, AppEnvironment.NonNegativeInt(name));
            Assert.True(AppEnvironment.IsSetToOne(name));

            Environment.SetEnvironmentVariable(name, null);
            Assert.Null(AppEnvironment.PositiveInt(name));
            Assert.Null(AppEnvironment.NonNegativeInt(name));
            Assert.False(AppEnvironment.IsSetToOne(name));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void DefaultOnlineServiceEndpointIsDocumentedPlaceholder()
    {
        Assert.Equal("http://127.0.0.1:1", ServiceEndpoints.DefaultOnlineServiceUrl);
        Assert.True(OnlineService.IsSupportedUrl(ServiceEndpoints.DefaultOnlineServiceUrl));
        Assert.False(OnlineService.ShouldWarnInsecure(ServiceEndpoints.DefaultOnlineServiceUrl));

        Assert.False(ServiceEndpoints.IsOnlineServiceConfigured(ServiceEndpoints.DefaultOnlineServiceUrl));
        Assert.False(Sync.IsConfigured(ServiceEndpoints.DefaultOnlineServiceUrl));

        const string configured = "https://share.example.test";
        Assert.True(ServiceEndpoints.IsOnlineServiceConfigured(configured));
        Assert.True(Sync.IsConfigured(configured));
    }
}
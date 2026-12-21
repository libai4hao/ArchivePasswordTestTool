using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using ArchivePasswordTestTool.Core;
using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 架构守卫：<c>ArchivePasswordTestTool.Core</c> 只能放纯策略与契约，
/// 不得直接依赖控制台、进程、网络、文件系统实现或基础设施编排类型。
/// 新抽出的阶段/执行策略必须放在 Core 下，否则这里会拦下。
/// </summary>
public sealed class ArchitectureTests
{
    private const string CoreNamespace = "ArchivePasswordTestTool.Core";

    private static readonly Type[] ForbiddenTypes =
    [
        typeof(Process),
        typeof(System.Net.Http.HttpClient),
        typeof(FileStream),
        typeof(StreamWriter),
        typeof(DirectoryInfo),
        typeof(Spectre.Console.AnsiConsole),
        typeof(ArchiveContext),
        typeof(Sync),
        typeof(HashcatRunner),
        typeof(MultiProcess),
        typeof(Runner),
        typeof(Options),
    ];

    [Fact]
    public void CoreTypesDoNotReferenceInfrastructureTypesInSignatures()
    {
        Assembly assembly = typeof(FailureClassifier).Assembly;
        Type[] coreTypes = assembly.GetTypes()
            .Where(type => type.Namespace == CoreNamespace)
            .ToArray();

        Assert.NotEmpty(coreTypes);

        List<string> violations = [];
        foreach (Type type in coreTypes)
        {
            foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                CheckType(field.FieldType, $"{type.Name}.{field.Name} (field)", violations);
            }

            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                CheckType(property.PropertyType, $"{type.Name}.{property.Name} (property)", violations);
            }

            foreach (ConstructorInfo constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                foreach (ParameterInfo parameter in constructor.GetParameters())
                {
                    CheckType(parameter.ParameterType, $"{type.Name}..ctor({parameter.Name})", violations);
                }
            }

            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                CheckType(method.ReturnType, $"{type.Name}.{method.Name} (return)", violations);
                foreach (ParameterInfo parameter in method.GetParameters())
                {
                    CheckType(parameter.ParameterType, $"{type.Name}.{method.Name}({parameter.Name})", violations);
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Core 层出现对基础设施类型的依赖：\n" + string.Join("\n", violations));
    }

    [Fact]
    public void CoreSourceFilesDoNotUseInfrastructureApis()
    {
        string coreDir = Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool", "Core");
        Assert.True(Directory.Exists(coreDir), $"未找到 Core 目录：{coreDir}");

        string[] patterns =
        [
            @"\bSpectre\.Console\b",
            @"\bSystem\.Diagnostics\b",
            @"\bSystem\.Net\.Http\b",
            @"\bAnsiConsole\b",
            @"\bFile\.",
            @"\bFileStream\b",
            @"\bDirectory\.",
            @"\bProcess\.Start\b",
            @"\bArchiveContext\b",
            @"\bHashcatRunner\b",
            @"\bMultiProcess\b",
            @"\bSync\.",
            @"\bnew\s+Options\b",
            @"\bRunner\b",
            @"\bUi\.",
        ];

        List<string> violations = [];
        foreach (string file in Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = ReadSourceWithoutComments(file);
            foreach (string pattern in patterns)
            {
                if (Regex.IsMatch(text, pattern))
                {
                    violations.Add($"{Path.GetFileName(file)} 命中禁止模式 {pattern}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Core 源文件使用了禁止的基础设施 API：\n" + string.Join("\n", violations));
    }

    /// <summary>
    /// 基础设施模块依赖 Core 契约，不反向依赖 Runner/BatchRunner（ARCHITECTURE.md 依赖方向）。
    /// 目录级源码扫描，避免为「有没有人逆向引用编排层」靠人工 review。
    /// </summary>
    [Fact]
    public void InfrastructureModulesDoNotReferenceRunner()
    {
        string[] infrastructureDirs = ["Hashcat", "Interop", "Formats", "FastFilter", "Proof", "Candidates"];
        string[] patterns = [@"\bRunner\b", @"\bBatchRunner\b"];

        List<string> violations = ScanDirectories(infrastructureDirs, patterns);
        Assert.True(violations.Count == 0,
            "基础设施模块出现对 Runner/BatchRunner 的反向依赖：\n" + string.Join("\n", violations));
    }

    /// <summary>
    /// CLI 只负责参数解析、配置与启动路由，不直接实现归档探测/执行规划/测密编排/账本，
    /// 也不反向引用在线服务客户端（默认地址等端点配置由 Configuration/ServiceEndpoints 提供）。
    /// </summary>
    [Fact]
    public void CliDoesNotReferenceArchiveOrExecutionBusinessTypes()
    {
        string[] patterns =
        [
            @"\bArchiveContext\b",
            @"\bArchiveFormatDetector\b",
            @"\bArchiveChecks\b",
            @"\bHashcatExporter\b",
            @"\bHashcatBackend\b",
            @"\bHashcatRunner\b",
            @"\bHashcatInstallLocator\b",
            @"\bOnlineService\b",
            @"\bPlanner\b",
            @"\bLedgerWriter\b",
            @"\bResumePlan\b",
            @"\bSync\.",
            @"\bStagePipeline\b",
        ];

        List<string> violations = ScanDirectories(["Cli"], patterns);
        Assert.True(violations.Count == 0,
            "Cli 直接引用了归档/执行业务类型：\n" + string.Join("\n", violations));
    }

    /// <summary>
    /// 环境变量读取必须集中在 Configuration/AppEnvironment.cs：
    /// 业务模块不能直接调用 <c>Environment.GetEnvironmentVariable</c>，也不能硬编码 APTT_* 变量名。
    /// 这样变量名与取值语义只有一处，测试里动态改变量仍能保持既有语义。
    /// </summary>
    [Fact]
    public void OnlyConfigurationModuleReadsEnvironmentVariables()
    {
        string root = Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool");
        string allowed = Path.GetFullPath(Path.Combine(root, "Configuration", "AppEnvironment.cs"));
        string[] patterns =
        [
            @"\bEnvironment\.GetEnvironmentVariable",
            @"""APTT_[A-Z0-9_]+""",
        ];

        List<string> violations = [];
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFullPath(file), allowed, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string text = ReadSourceWithoutComments(file);
            foreach (string pattern in patterns)
            {
                if (Regex.IsMatch(text, pattern))
                {
                    violations.Add($"{Path.GetRelativePath(root, file)} 命中禁止模式 {pattern}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "环境变量读取未集中到 Configuration/AppEnvironment.cs：\n" + string.Join("\n", violations));
    }

    private static List<string> ScanDirectories(string[] relativeDirs, string[] patterns)
    {
        List<string> violations = [];
        foreach (string relativeDir in relativeDirs)
        {
            string dir = Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool", relativeDir);
            Assert.True(Directory.Exists(dir), $"未找到目录：{dir}");

            foreach (string file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                string text = ReadSourceWithoutComments(file);
                foreach (string pattern in patterns)
                {
                    if (Regex.IsMatch(text, pattern))
                    {
                        violations.Add($"{relativeDir}/{Path.GetFileName(file)} 命中禁止模式 {pattern}");
                    }
                }
            }
        }

        return violations;
    }

    /// <summary>去掉块注释与行注释，避免说明文字触发误报</summary>
    private static string ReadSourceWithoutComments(string file)
    {
        string text = File.ReadAllText(file);
        text = Regex.Replace(text, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(text, @"(?m)//.*$", string.Empty);
    }

    private static void CheckType(Type type, string location, List<string> violations)
    {
        if (type.IsByRef || type.IsArray || type.IsPointer)
        {
            type = type.GetElementType()!;
        }

        if (type.IsGenericType)
        {
            foreach (Type argument in type.GetGenericArguments())
            {
                CheckType(argument, location, violations);
            }
        }

        if (ForbiddenTypes.Any(forbidden => forbidden == type))
        {
            violations.Add($"{location} 引用了 {type.FullName}");
        }
    }
}
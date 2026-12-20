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
        ];

        List<string> violations = [];
        foreach (string file in Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(file);
            // 去掉块注释与行注释，避免说明文字触发误报
            text = Regex.Replace(text, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
            text = Regex.Replace(text, @"(?m)//.*$", string.Empty);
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
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProofServer;

/// <summary>一条共享记录：某个 id 对应的密码，以及提交时本地给出的结论。</summary>
internal sealed class PasswordRecord
{
    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

    /// <summary><c>ok</c>（提交方完整解包成功）或 <c>wrong</c>（负票）</summary>
    [JsonPropertyName("result")]
    public string Result { get; set; } = string.Empty;

    /// <summary>首次写入时间（UTC，ISO 8601）</summary>
    [JsonPropertyName("created")]
    public string Created { get; set; } = string.Empty;

    /// <summary>最后一次写入时间（UTC，ISO 8601）</summary>
    [JsonPropertyName("updated")]
    public string Updated { get; set; } = string.Empty;
}

/// <summary>
/// 极简密码库：内存字典 + 每次变更落一个 JSON 文件。
/// <para>
/// 为什么不做数据库：参考实现要能被一眼看懂、拷走就能跑。真实部署请换成带事务的存储，
/// 并把写入放进队列（这里每次变更都同步写盘，只为在崩溃后仍能重启恢复）。
/// </para>
/// <para>
/// 写入用「临时文件 + 原子替换」：直接覆盖原文件时若进程在写到一半被杀，
/// 留下的是半截 JSON——重启后整个库都读不出来。
/// </para>
/// </summary>
internal sealed class PasswordStore(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object gate = new();
    private readonly Dictionary<string, PasswordRecord> records = Load(path);

    public int Count
    {
        get
        {
            lock (gate)
            {
                return records.Count;
            }
        }
    }

    /// <summary>查询；无记录返回 null</summary>
    public string? Find(string id)
    {
        lock (gate)
        {
            return records.TryGetValue(id, out PasswordRecord? record) ? record.Password : null;
        }
    }

    /// <summary>
    /// 写入/更新一条记录。同一 id 提交同一个密码视为幂等（只更新 updated）。
    /// 返回是否新建。
    /// </summary>
    public bool Put(string id, string password, string result)
    {
        lock (gate)
        {
            string now = DateTime.UtcNow.ToString("O");
            bool created = !records.TryGetValue(id, out PasswordRecord? record);

            if (created)
            {
                record = new PasswordRecord { Created = now };
                records[id] = record!;
            }

            record!.Password = password;
            record.Result = result;
            record.Updated = now;

            Persist();
            return created;
        }
    }

    private void Persist()
    {
        string full = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            _ = Directory.CreateDirectory(directory);
        }

        string temp = full + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(records, Options));
        File.Move(temp, full, overwrite: true);
    }

    private static Dictionary<string, PasswordRecord> Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new Dictionary<string, PasswordRecord>(StringComparer.Ordinal);
            }

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<Dictionary<string, PasswordRecord>>(json, Options)
                ?? new Dictionary<string, PasswordRecord>(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            // 库读不出来不能静默当成空库继续跑：那样会把已有记录在下次写入时整体覆盖掉
            throw new InvalidOperationException($"无法读取密码库 {path}：{ex.Message}", ex);
        }
    }
}

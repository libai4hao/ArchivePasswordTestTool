using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProofServer;

/// <summary>某个 id 下的一个候选密码及其投票数（ok = 提交方完整解包成功，wrong = 负票）。</summary>
internal sealed class PasswordCandidate
{
    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

    [JsonPropertyName("okVotes")]
    public int OkVotes { get; set; }

    [JsonPropertyName("wrongVotes")]
    public int WrongVotes { get; set; }

    /// <summary>
    /// PoW 已通过只代表提交方付出了内存成本（proofStatus = valid），不代表密码正确：
    /// 参考服务端没有独立验密能力，verification 永远是 unverified，客户端命中后必须本地解包确认。
    /// </summary>
    [JsonPropertyName("verification")]
    public string Verification { get; set; } = "unverified";

    [JsonPropertyName("proofStatus")]
    public string ProofStatus { get; set; } = "valid";

    [JsonPropertyName("firstSeen")]
    public string FirstSeen { get; set; } = string.Empty;

    [JsonPropertyName("lastSeen")]
    public string LastSeen { get; set; } = string.Empty;

    [JsonIgnore]
    public int Score => OkVotes - WrongVotes;
}

/// <summary>一个 id 的全部候选。不再只有一个密码字段：任何一次提交都只能给自己的候选加票，不能覆盖别人。</summary>
internal sealed class PasswordEntry
{
    [JsonPropertyName("candidates")]
    public List<PasswordCandidate> Candidates { get; set; } = [];
}

/// <summary>旧版单密码记录（仅用于读取旧库并迁移为候选/票数模型）。</summary>
internal sealed class LegacyPasswordRecord
{
    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

    [JsonPropertyName("result")]
    public string Result { get; set; } = string.Empty;

    [JsonPropertyName("created")]
    public string Created { get; set; } = string.Empty;

    [JsonPropertyName("updated")]
    public string Updated { get; set; } = string.Empty;
}

/// <summary>一次提交写入后的票数回执（供日志/测试断言）。</summary>
internal readonly record struct PutOutcome(
    bool CreatedEntry, bool AddedCandidate, int OkVotes, int WrongVotes, bool Stored);

/// <summary>
/// 密码库：内存字典 + 每次变更落一个 JSON 文件。
/// <para>
/// <b>候选/票数模型（防投毒）</b>：同一 id 下可以并存多个候选，每次提交只增加对应候选的
/// ok/wrong 票数，<b>永远不会改写或删除别的候选</b>。查询时返回「至少有一张 ok 票、且净票数
/// （ok − wrong）最高」的候选；负票只能降低排序，不能把唯一有 ok 票的密码藏掉。
/// 单票伪造仍需重新计算一份工作量证明；想用另一条密码盖过合法记录，必须付出更多 PoW，
/// 而不能用一次 wrong/ok 提交把原记录顶掉。
/// </para>
/// <para>
/// 为什么不做数据库：参考实现要能被一眼看懂、拷走就能跑。真实部署请换成带事务的存储、
/// 严格的账号/来源认证与独立验密，这里每次变更同步写盘只为崩溃后可恢复。
/// </para>
/// <para>
/// 写入用「临时文件 + 原子替换」：直接覆盖原文件时若进程在写到一半被杀，
/// 留下的是半截 JSON——重启后整个库都读不出来。
/// </para>
/// </summary>
internal sealed class PasswordStore
{
    /// <summary>单个 id 允许保留的候选上限：达到上限后新密码不再入库（防止刷候选把库撑爆/挤掉旧候选）</summary>
    public const int MaxCandidatesPerId = 8;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object gate = new();
    private readonly string path;
    private readonly Dictionary<string, PasswordEntry> records;
    private bool warnedAboutFullEntry;

    public PasswordStore(string path)
    {
        this.path = path;
        (records, bool migrated) = Load(path);
        if (migrated)
        {
            // 旧格式（每 id 一个密码）读入后立刻按新格式回写，避免后续崩溃回到旧文件后丢失迁移结果
            lock (gate)
            {
                Persist();
            }
        }
    }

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

    /// <summary>
    /// 查询最优候选：只在拿到过至少一张 ok 票的候选里选，按净票数（ok − wrong）降序、
    /// ok 票降序、最近提交时间降序取第一；没有任何 ok 票返回 null。
    /// </summary>
    public string? Find(string id)
    {
        lock (gate)
        {
            return BestCandidate(id)?.Password;
        }
    }

    /// <summary>某个 id 下最优候选（测试与日志用；无 ok 票返回 null）</summary>
    public PasswordCandidate? BestCandidate(string id)
    {
        if (!records.TryGetValue(id, out PasswordEntry? entry))
        {
            return null;
        }

        PasswordCandidate? best = null;
        foreach (PasswordCandidate candidate in entry.Candidates)
        {
            if (candidate.OkVotes <= 0)
            {
                continue;
            }

            if (best is null
                || candidate.Score > best.Score
                || (candidate.Score == best.Score && candidate.OkVotes > best.OkVotes)
                || (candidate.Score == best.Score && candidate.OkVotes == best.OkVotes
                    && string.CompareOrdinal(candidate.LastSeen, best.LastSeen) > 0))
            {
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>列出某个 id 下全部候选（快照，测试用）</summary>
    public IReadOnlyList<PasswordCandidate> ListCandidates(string id)
    {
        lock (gate)
        {
            if (!records.TryGetValue(id, out PasswordEntry? entry))
            {
                return [];
            }

            return [.. entry.Candidates.Select(c => new PasswordCandidate
            {
                Password = c.Password,
                OkVotes = c.OkVotes,
                WrongVotes = c.WrongVotes,
                FirstSeen = c.FirstSeen,
                LastSeen = c.LastSeen,
            })];
        }
    }

    /// <summary>
    /// 为 (id, password) 投一票：ok 记 okVotes+1，其余一律记 wrongVotes+1。
    /// 已有候选只改自己的票数；新密码在候选未满时追加；候选已满时拒绝新密码且不改任何记录。
    /// </summary>
    public PutOutcome Put(string id, string password, string result)
    {
        bool ok = result == "ok";

        lock (gate)
        {
            string now = DateTime.UtcNow.ToString("O");

            if (!records.TryGetValue(id, out PasswordEntry? entry))
            {
                var fresh = new PasswordCandidate
                {
                    Password = password,
                    OkVotes = ok ? 1 : 0,
                    WrongVotes = ok ? 0 : 1,
                    FirstSeen = now,
                    LastSeen = now,
                };
                records[id] = new PasswordEntry { Candidates = [fresh] };
                Persist();
                return new PutOutcome(true, true, fresh.OkVotes, fresh.WrongVotes, true);
            }

            foreach (PasswordCandidate candidate in entry.Candidates)
            {
                if (string.Equals(candidate.Password, password, StringComparison.Ordinal))
                {
                    if (ok)
                    {
                        candidate.OkVotes++;
                    }
                    else
                    {
                        candidate.WrongVotes++;
                    }

                    candidate.LastSeen = now;
                    Persist();
                    return new PutOutcome(false, false, candidate.OkVotes, candidate.WrongVotes, true);
                }
            }

            if (entry.Candidates.Count >= MaxCandidatesPerId)
            {
                // 库/条目容量保护：满了之后不再接受新候选，已有候选不受影响
                warnedAboutFullEntry = true;
                return new PutOutcome(false, false, 0, 0, false);
            }

            var added = new PasswordCandidate
            {
                Password = password,
                OkVotes = ok ? 1 : 0,
                WrongVotes = ok ? 0 : 1,
                FirstSeen = now,
                LastSeen = now,
            };
            entry.Candidates.Add(added);
            Persist();
            return new PutOutcome(false, true, added.OkVotes, added.WrongVotes, true);
        }
    }

    public bool WarningAboutFullEntryIssued => warnedAboutFullEntry;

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

    private static (Dictionary<string, PasswordEntry> Records, bool Migrated) Load(string path)
    {
        var records = new Dictionary<string, PasswordEntry>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(path))
            {
                return (records, false);
            }

            string json = File.ReadAllText(path);
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("顶层必须是 JSON 对象（id → 记录）");
            }

            bool migrated = false;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                JsonElement value = property.Value;

                // 新格式带 candidates 数组；旧格式是 { password, result, created, updated }
                if (value.ValueKind == JsonValueKind.Object
                    && value.TryGetProperty("candidates", out JsonElement candidates)
                    && candidates.ValueKind == JsonValueKind.Array)
                {
                    PasswordEntry? entry = value.Deserialize<PasswordEntry>(Options);
                    if (entry?.Candidates is null)
                    {
                        throw new JsonException($"id {property.Name} 的候选列表不合法");
                    }

                    records[property.Name] = entry;
                    continue;
                }

                LegacyPasswordRecord? legacy = value.Deserialize<LegacyPasswordRecord>(Options);
                if (legacy is null || string.IsNullOrEmpty(legacy.Password))
                {
                    throw new JsonException($"id {property.Name} 是既不合法也不是旧格式的记录");
                }

                bool ok = legacy.Result == "ok";
                records[property.Name] = new PasswordEntry
                {
                    Candidates =
                    [
                        new PasswordCandidate
                        {
                            Password = legacy.Password,
                            OkVotes = ok ? 1 : 0,
                            WrongVotes = ok ? 0 : 1,
                            FirstSeen = string.IsNullOrEmpty(legacy.Created) ? legacy.Updated : legacy.Created,
                            LastSeen = string.IsNullOrEmpty(legacy.Updated) ? legacy.Created : legacy.Updated,
                        },
                    ],
                };
                migrated = true;
            }

            return (records, migrated);
        }
        catch (Exception ex)
        {
            // 库读不出来不能静默当成空库继续跑：那样会把已有记录在下次写入时整体覆盖掉
            throw new InvalidOperationException($"无法读取密码库 {path}：{ex.Message}", ex);
        }
    }
}
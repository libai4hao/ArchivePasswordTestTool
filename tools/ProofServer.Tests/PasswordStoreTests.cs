using System.Text.Json;

namespace ProofServer.Tests;

/// <summary>候选/票数模型：防覆盖、排序、旧库迁移与容量上限。</summary>
public sealed class PasswordStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ApttProofStore-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public PasswordStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "passwords.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void WrongVoteForOtherPasswordDoesNotReplaceConfirmedPassword()
    {
        var store = new PasswordStore(_path);

        store.Put("id-1", "good", "ok");
        store.Put("id-1", "evil", "wrong");

        Assert.Equal("good", store.Find("id-1"));
        IReadOnlyList<PasswordCandidate> candidates = store.ListCandidates("id-1");
        Assert.Equal(2, candidates.Count);
        Assert.Contains(candidates, c => c.Password == "good" && c.OkVotes == 1 && c.WrongVotes == 0);
        Assert.Contains(candidates, c => c.Password == "evil" && c.OkVotes == 0 && c.WrongVotes == 1);
    }

    [Fact]
    public void OneWrongVoteCannotHideTheOnlyConfirmedPassword()
    {
        var store = new PasswordStore(_path);

        store.Put("id-1", "good", "ok");
        store.Put("id-1", "good", "wrong");

        // 净票数降为 0，但仍有一张 ok 票：负票只能降排序，不能把唯一确认过的密码藏掉
        Assert.Equal("good", store.Find("id-1"));
        Assert.Equal(0, store.BestCandidate("id-1")!.Score);
    }

    [Fact]
    public void CandidatesAreRankedByNetVotesThenOkVotes()
    {
        var store = new PasswordStore(_path);

        store.Put("id-1", "a", "ok");
        store.Put("id-1", "b", "ok");
        store.Put("id-1", "b", "ok");
        store.Put("id-1", "a", "wrong");
        store.Put("id-1", "a", "wrong");

        // a: ok 1 / wrong 2 → 净 -1；b: ok 2 / wrong 0 → 净 2
        Assert.Equal("b", store.Find("id-1"));
        Assert.Equal(2, store.BestCandidate("id-1")!.OkVotes);
    }

    [Fact]
    public void OnlyWrongVotesYieldNoResult()
    {
        var store = new PasswordStore(_path);

        store.Put("id-1", "nope", "wrong");

        Assert.Null(store.Find("id-1"));
        Assert.Null(store.BestCandidate("id-1"));
    }

    [Fact]
    public void PersistedVotesSurviveReload()
    {
        var store = new PasswordStore(_path);
        store.Put("id-1", "good", "ok");
        store.Put("id-1", "evil", "wrong");
        store.Put("id-1", "evil", "ok");

        var reloaded = new PasswordStore(_path);

        IReadOnlyList<PasswordCandidate> candidates = reloaded.ListCandidates("id-1");
        Assert.Equal(2, candidates.Count);
        PasswordCandidate evil = Assert.Single(candidates, c => c.Password == "evil");
        Assert.Equal(1, evil.OkVotes);
        Assert.Equal(1, evil.WrongVotes);
        Assert.Equal("good", reloaded.Find("id-1")); // 同为净 1，good 的 ok 票相同；这里只要求确定返回其一
    }

    [Fact]
    public void LegacySinglePasswordFileIsMigratedToCandidates()
    {
        File.WriteAllText(_path, """
            {
              "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa": {
                "password": "legacy-ok",
                "result": "ok",
                "created": "2026-01-01T00:00:00Z",
                "updated": "2026-01-02T00:00:00Z"
              },
              "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb": {
                "password": "legacy-wrong",
                "result": "wrong",
                "created": "2026-01-01T00:00:00Z",
                "updated": "2026-01-02T00:00:00Z"
              }
            }
            """);

        var store = new PasswordStore(_path);

        Assert.Equal("legacy-ok", store.Find("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
        Assert.Null(store.Find("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"));

        // 迁移结果立即回写为新格式：后续新提交不会覆盖旧记录
        store.Put("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "attacker", "wrong");
        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(_path));
        JsonElement entry = parsed.RootElement.GetProperty("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        Assert.Equal(2, entry.GetProperty("candidates").GetArrayLength());
        Assert.Equal("legacy-ok", store.Find("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
    }

    [Fact]
    public void CorruptFileThrowsInsteadOfBecomingEmpty()
    {
        File.WriteAllText(_path, "{ not json");

        Assert.Throws<InvalidOperationException>(() => new PasswordStore(_path));
    }

    [Fact]
    public void CandidateCountIsCappedAndExistingCandidatesStayIntact()
    {
        var store = new PasswordStore(_path);
        store.Put("id-1", "p0", "ok");

        for (int i = 1; i < PasswordStore.MaxCandidatesPerId; i++)
        {
            store.Put("id-1", $"p{i}", "ok");
        }

        Assert.Equal(PasswordStore.MaxCandidatesPerId, store.ListCandidates("id-1").Count);
        PutOutcome rejected = store.Put("id-1", "overflow", "ok");
        Assert.False(rejected.Stored);
        Assert.Equal(PasswordStore.MaxCandidatesPerId, store.ListCandidates("id-1").Count);
        Assert.DoesNotContain(store.ListCandidates("id-1"), c => c.Password == "overflow");
        // 原有 8 个候选全部保留、排序仍只在这些候选里挑一个
        string? best = store.Find("id-1");
        Assert.NotNull(best);
        Assert.StartsWith("p", best);
    }
}
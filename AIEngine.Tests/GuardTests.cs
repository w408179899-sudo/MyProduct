
using AIEngine.Core;
using Xunit;
using Microsoft.Data.Sqlite;
public sealed class GuardTests
{
    [Fact]
    public void StaleAndLate()
    {
        var b = new Binding("p", "i", "s", "ep", "route", "m", "profile", "model", 3);
        var r = new Request("d", b, new Snapshot("s1", 0, 1000, "c", "{}", true),
            [new Candidate("r", "right", "{}", [], true)], 10);
        var a = new Advice("d", b, "s1", "r", Reject.None, null, null);
        Assert.Equal(Reject.None, Guard.Check(r, a, b, 9));
        Assert.Equal(Reject.Timeout, Guard.Check(r, a, b, 10));
        Assert.Equal(Reject.Stale, Guard.Check(r, a, b with { Profile = "other" }, 9));
        Assert.Equal(Reject.Stale, Guard.Check(r, a, b with { Epoch = 4 }, 9));
        Assert.Equal(Reject.Illegal, Guard.Check(r, a with { Id = "x" }, b, 9));
    }
    [Fact]
    public void NativeSqlite()
    {
        SQLitePCL.Batteries_V2.Init();
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 42";
        Assert.Equal(42L, cmd.ExecuteScalar());
    }
}

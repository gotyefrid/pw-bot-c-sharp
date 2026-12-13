using System;
using System.IO;
using System.Linq;
using Notes.Core.Custom.Jade;
using Xunit;

namespace Notes.Tests.Custom.Jade;

/// <summary>
/// Файловое состояние автояшмы: путь по серверу и RoleID, только долговечные отметки,
/// смена дня как в памяти, атомарная запись и испорченный файл без падения.
/// </summary>
public sealed class JadeStateFileTests : IDisposable
{
    private const string Server = "pwclassic136";
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "notes-jade-state-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Тестовую папку уберёт следующая уборка.
        }
        catch (UnauthorizedAccessException)
        {
            // То же.
        }
    }

    [Fact]
    public void SaveAndLoadKeepDurableFieldsOnly()
    {
        var store = new JsonJadeStateStore(Server, _root);
        var memory = new JadeMemoryState
        {
            DayKey = "20261210",
            CompletedDayKey = "20261210",
            DeliveredDayKey = "20261209",
            DeliveredAtUnix = 1765300000,
            RewardExpected = true,
            RewardClaimedToday = true,
            AcceptedProvisional = true,
            DeliveryPending = true,
            DeliveryBagBefore = 5,
        };
        memory.Plan.JadeLevel = 3;
        memory.RejectCat(77, 1000, 5000, 1);

        store.Save(0x1234, memory);

        string path = store.PathFor(0x1234);
        Assert.True(File.Exists(path));
        string json = File.ReadAllText(path);
        Assert.Contains("\"dayKey\"", json);
        Assert.Contains("\"deliveredAtUnix\"", json);
        Assert.Contains("\"deliveryBagBefore\"", json);
        Assert.DoesNotContain("\"plan\"", json);
        Assert.DoesNotContain("\"rejectedCats\"", json);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));

        JadeMemoryState loaded = new JsonJadeStateStore(Server, _root).Load(0x1234, 20261210);

        Assert.Equal("20261210", loaded.DayKey);
        Assert.Equal("20261210", loaded.CompletedDayKey);
        Assert.Equal("20261209", loaded.DeliveredDayKey);
        Assert.Equal(1765300000, loaded.DeliveredAtUnix);
        Assert.True(loaded.RewardExpected);
        Assert.True(loaded.RewardClaimedToday);
        Assert.True(loaded.AcceptedProvisional);
        Assert.True(loaded.DeliveryPending);
        Assert.Equal(5u, loaded.DeliveryBagBefore);
        // Монотонное время процесса не переживает перезапуск: оркестратор
        // выставит DeliveryStartedAtMs = nowMs в LoadState.
        Assert.Equal(0UL, loaded.DeliveryStartedAtMs);
        Assert.Equal(0, loaded.Plan.JadeLevel);
        Assert.Empty(loaded.RejectedCats);
    }

    [Fact]
    public void NewDayStartsLikeInMemoryStore()
    {
        var store = new JsonJadeStateStore(Server, _root);
        store.Save(42, new JadeMemoryState
        {
            DayKey = "20261210",
            CompletedDayKey = "20261210",
            DeliveredDayKey = "20261210",
            DeliveredAtUnix = 1765300000,
            RewardClaimedToday = false,
            AcceptedProvisional = true,
            Reconciled = true,
            DeliveryPending = true,
            DeliveryBagBefore = 5,
            Stage = Stage.DoneToday,
        });

        JadeMemoryState nextDay = new JsonJadeStateStore(Server, _root).Load(42, 20261211);

        Assert.Equal("20261211", nextDay.DayKey);
        Assert.Equal("", nextDay.CompletedDayKey);
        Assert.Equal("20261210", nextDay.DeliveredDayKey);
        Assert.Equal(1765300000, nextDay.DeliveredAtUnix);
        Assert.True(nextDay.RewardExpected);
        Assert.False(nextDay.RewardClaimedToday);
        Assert.False(nextDay.AcceptedProvisional);
        Assert.False(nextDay.Reconciled);
        Assert.False(nextDay.DeliveryPending);
        Assert.Equal(0u, nextDay.DeliveryBagBefore);
        Assert.Equal(Stage.Reconciling, nextDay.Stage);
    }

    [Fact]
    public void ServerAndRoleHaveSeparateFiles()
    {
        var store = new JsonJadeStateStore(Server, _root);
        store.Save(1, new JadeMemoryState { DayKey = "20261210", CompletedDayKey = "20261210" });
        store.Save(2, new JadeMemoryState { DayKey = "20261210", CompletedDayKey = "20261209" });

        JadeMemoryState first = store.Load(1, 20261210);
        JadeMemoryState second = store.Load(2, 20261210);
        JadeMemoryState otherServer = new JsonJadeStateStore("other", _root).Load(1, 20261210);

        Assert.Equal("20261210", first.CompletedDayKey);
        Assert.Equal("20261209", second.CompletedDayKey);
        Assert.Equal("", otherServer.CompletedDayKey);
        Assert.Contains(Path.Combine(Server, "1.json"), store.PathFor(1));
        Assert.NotEqual(store.PathFor(1), store.PathFor(2));
    }

    [Fact]
    public void RepeatedLoadKeepsDeliveredAndReward()
    {
        var store = new JsonJadeStateStore(Server, _root);
        store.Save(9, new JadeMemoryState
        {
            DayKey = "20261210",
            DeliveredDayKey = "20261210",
            DeliveredAtUnix = 1765300000,
            RewardExpected = true,
            DeliveryPending = true,
            DeliveryBagBefore = 5,
        });

        JadeMemoryState first = store.Load(9, 20261210);
        JadeMemoryState second = store.Load(9, 20261210);

        Assert.Equal("20261210", first.DeliveredDayKey);
        Assert.True(first.RewardExpected);
        Assert.Equal(first.DeliveredDayKey, second.DeliveredDayKey);
        Assert.Equal(first.DeliveredAtUnix, second.DeliveredAtUnix);
        Assert.True(second.RewardExpected);
        Assert.True(second.DeliveryPending);
        Assert.Equal(5u, second.DeliveryBagBefore);
    }

    [Fact]
    public void BrokenFileBecomesBadAndStartsEmpty()
    {
        var store = new JsonJadeStateStore(Server, _root);
        string path = store.PathFor(5);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ это не json");

        JadeMemoryState memory = store.Load(5, 20261210);

        Assert.Equal("20261210", memory.DayKey);
        Assert.Equal("", memory.CompletedDayKey);
        Assert.False(memory.RewardExpected);
        Assert.True(File.Exists(path + ".bad"));
        Assert.False(store.LastProblem is null);
    }

    [Fact]
    public void RemoveDeletesOnlyRoleFile()
    {
        var store = new JsonJadeStateStore(Server, _root);
        store.Save(3, new JadeMemoryState { DayKey = "20261210" });
        store.Save(4, new JadeMemoryState { DayKey = "20261210" });

        store.Remove(3);

        Assert.False(File.Exists(store.PathFor(3)));
        Assert.True(File.Exists(store.PathFor(4)));
    }
}

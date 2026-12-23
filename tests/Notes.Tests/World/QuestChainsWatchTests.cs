using System;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Когда таблица заданий готова и когда её читать заново.</summary>
public class QuestChainsWatchTests
{
    private DateTime _now = new(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc);
    private QuestTableStamp? _stamp;
    private bool _fails;
    private int _reads, _changed;
    private readonly QuestChainsWatch _watch;

    public QuestChainsWatchTests()
        => _watch = new QuestChainsWatch(() => _stamp, () =>
        {
            _reads++;
            return _fails ? null : new QuestChains([new QuestLink((int)_stamp!.Value.Count, 0, [], 0, [])]);
        }, () => _changed++, () => _now, load => load());

    private QuestChains? After(double seconds)
    {
        for (var left = seconds; left > 0; left -= 0.5)
        {
            _now += TimeSpan.FromSeconds(0.5);
            _watch.Current();
        }
        return _watch.Current();
    }

    [Fact]
    public void Growing_table_is_not_read_until_it_settles()
    {
        for (var count = 1u; count <= 10; count++)
        {
            _stamp = new QuestTableStamp(1, 2, count * 100);
            Assert.Null(After(1));
        }
        Assert.Equal(0, _reads);

        Assert.True(After(3)!.Exists(1000));
        After(60);
        Assert.Equal((1, 1), (_reads, _changed));
    }

    // Задания сервера пришли после паузы; вход заново — таблица на другом месте или на том же с тем же числом
    [Theory]
    [InlineData(1u, 128u)]
    [InlineData(5u, 100u)]
    [InlineData(1u, 100u)]
    public void Changed_table_is_read_again_and_not_known_meanwhile(uint begin, uint count)
    {
        _stamp = new QuestTableStamp(1, 2, 100);
        var old = After(3);
        Assert.NotNull(old);

        _stamp = null;
        Assert.Null(After(1));
        _stamp = new QuestTableStamp(begin, 2, count);
        Assert.Null(After(1));

        var fresh = After(3);
        Assert.NotNull(fresh);
        Assert.NotSame(old, fresh);
        Assert.Equal((2, 2), (_reads, _changed));
    }

    [Fact]
    public void Failed_read_is_repeated_more_and_more_rarely()
    {
        (_stamp, _fails) = (new QuestTableStamp(1, 2, 100), true);
        Assert.Null(After(5));
        Assert.Equal(2, _reads);
        After(600);
        Assert.InRange(_reads, 10, 16);

        _fails = false;
        Assert.NotNull(After(61));
    }
}

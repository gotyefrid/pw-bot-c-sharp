using System;
using System.Linq;

namespace Notes.Core.Brain;

/// <summary>
/// Когда наступает учёба: уровень персонажа кратен <see cref="Settings.DevelopSettings.LearnEvery"/> (5 → 5, 10, 15…). «Старт» ровно на
/// таком уровне — наступила, между ними — ждём следующего. Наступившая держится, пока её не закроют (<see cref="Done"/>), и на
/// следующих уровнях. Через уровень перескочили — он в счёт. Между запусками не хранится: выученное видно в игре.
/// </summary>
public sealed class LearnSchedule
{
    private int? _level;
    private int _every;
    private string _rules = "";

    /// <summary>Учёба наступила и ещё не закрыта.</summary>
    public bool Due { get; private set; }

    /// <summary>На каком уровне наступила нынешняя учёба.</summary>
    public int Stage => (_level ?? 0) / Math.Max(1, _every) * _every;

    /// <summary>
    /// Каждый ход: уровень персонажа, «на каждом N-м» и правила игрока одной строкой (ограничения, запас денег). Игрок сменил правила на
    /// уровне учёбы — она снова наступила, как при «Старт».
    /// </summary>
    /// <returns>Наступила новая ступень (и когда прошлая ещё не закрыта).</returns>
    public bool Look(int level, int every, string rules = "")
    {
        var start = _level is null || _every != every;
        var came = start ? level % every == 0 : level / every > _level / every || rules != _rules && level % every == 0;
        Due = came || !start && Due;
        // Уровень потерян и набран снова — той же учёбы второй раз нет
        (_level, _every, _rules) = (Math.Max(level, _every == every ? _level ?? 0 : 0), every, rules);
        return came;
    }

    public void Done() => Due = false;

    /// <summary>На каком уровне наступит следующая учёба: уровень потерян — та, что уже была, второй раз не наступит.</summary>
    public int NextLevel => Next(_level ?? 0, Math.Max(1, _every));

    /// <summary>Следующий уровень учёбы после <paramref name="level"/>.</summary>
    public static int Next(int level, int every) => (level / every + 1) * every;

    /// <summary>Какие это уровни — для окна: «5, 10, 15, 20… следующий: 25»; уровень персонажа неизвестен — без «следующий».</summary>
    public static string Example(int every, int? level)
        => (every == 1 ? "каждый уровень подряд," : string.Join(", ", Enumerable.Range(1, 4).Select(i => i * every)) + "…")
           + (level is { } now ? $" следующий: {Next(now, every)}" : "");

    public void Reset() => (_level, _every, _rules, Due) = (null, 0, "", false);
}

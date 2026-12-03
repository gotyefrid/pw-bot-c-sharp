using System;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Где сесть не в воду. Вода — по файлам клиента (<see cref="Navigation.PathPlanner.WaterDepth"/>): в воде наземного пета не
/// призвать (и по колено), а с полёта в воду — потом выбираться. Место ещё не прочитано или карты нет — считаем сушей.
/// </summary>
public static class DryLand
{
    /// <summary>Дальше этого сухое место не ищем, м.</summary>
    public const float Search = 40f;

    /// <summary>Под точкой вода.</summary>
    public static bool Wet(BrainContext c, float x, float y) => c.Planner?.WaterDepth(x, y) > 0;

    /// <summary>
    /// Ближайшее сухое место вокруг <paramref name="from"/> (на его высоте): кольца через 5 м до <paramref name="search"/> м, 24
    /// направления; на кольце — с самой большой оценкой <paramref name="score"/> (не меньше <paramref name="minScore"/>; без оценки —
    /// первое). null — нет.
    /// </summary>
    public static Position? Nearest(BrainContext c, Position from, float search = Search, Func<float, float, float>? score = null,
        float minScore = float.MinValue)
    {
        for (var r = 5f; r <= search; r += 5f)
        {
            Position? best = null;
            var bestScore = minScore;
            const int directions = 24;
            for (var i = 0; i < directions; i++)
            {
                var angle = 2 * Math.PI * i / directions;
                var x = from.X + r * (float)Math.Cos(angle);
                var y = from.Y + r * (float)Math.Sin(angle);
                var s = score?.Invoke(x, y) ?? 0;
                if (s < bestScore || Wet(c, x, y))
                    continue;
                if (score is null)
                    return new Position(x, from.Height, y);
                (best, bestScore) = (new Position(x, from.Height, y), s);
            }
            if (best is not null)
                return best;
        }
        return null;
    }
}

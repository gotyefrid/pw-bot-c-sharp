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

    /// <summary>
    /// Под точкой вода. <paramref name="h"/> — высота перса (ног): под ним пол с этой высоты — на чём стоит или куда сядет с полёта
    /// (мост над водой — суша, под мостом — вода).
    /// </summary>
    public static bool Wet(BrainContext c, float x, float y, float h) => c.Planner?.WaterDepth(x, y, h) > 0;

    /// <summary>Вода ближе <paramref name="radius"/> м (или под точкой); <paramref name="h"/> — как в <see cref="Wet"/>.</summary>
    public static bool NearWater(BrainContext c, float x, float y, float radius, float h)
        => radius <= 0 ? Wet(c, x, y, h) : c.Planner?.WaterWithin(x, y, radius, h) == true;

    /// <summary>
    /// Ближайшее сухое место вокруг <paramref name="from"/> (на его высоте): кольца через 5 м до <paramref name="search"/> м, 24
    /// направления; на кольце — с самой большой оценкой <paramref name="score"/> (не меньше <paramref name="minScore"/>; без оценки —
    /// первое). Сухое — и воды ближе <paramref name="clear"/> м нет (там садимся звать наземного пета: он появляется рядом). null — нет.
    /// </summary>
    public static Position? Nearest(BrainContext c, Position from, float search = Search, Func<float, float, float>? score = null,
        float minScore = float.MinValue, float clear = WaterHere.ShoreRadius)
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
                if (s < bestScore || NearWater(c, x, y, clear, from.Height))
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

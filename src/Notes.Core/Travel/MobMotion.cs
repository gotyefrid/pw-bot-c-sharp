using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Куда идут мобы: по снимкам за последние <see cref="Window"/> — скорость каждого (м/с). Нужна обходу агра: моб идёт вправо —
/// обходить слева, а не догонять его каждым пересчётом пути. Стоит или топчется (медленнее <see cref="MinSpeed"/>) — скорость 0.
/// Мобы в PW ходят перебежками и разворачиваются — дальше <see cref="MaxAhead"/> с и <see cref="MaxStrip"/> м вперёд не загадываем.
/// </summary>
public sealed class MobMotion
{
    /// <summary>По скольким секундам снимков судим о скорости.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(1.5);

    // Меньше половины секунды снимков — скорость не судим (рывок, первый снимок)
    private static readonly TimeSpan MinSpan = TimeSpan.FromSeconds(0.4);

    /// <summary>Медленнее — стоит, м/с.</summary>
    public const float MinSpeed = 0.5f;

    /// <summary>Дальше этого вперёд не загадываем, с: обход шара 15–20 м занимает дольше 5 с, а мобы разворачиваются.</summary>
    public const float MaxAhead = 8f;

    /// <summary>Длина полосы шаров вперёд по ходу, м: длиннее — лишние перестройки кусков сетки каждые 0,5 с.</summary>
    public const float MaxStrip = 25f;

    private readonly object _lock = new();
    private readonly Dictionary<uint, List<(DateTime Time, Position At)>> _seen = [];

    /// <summary>Запомнить, где мобы сейчас.</summary>
    public void Observe(DateTime now, IEnumerable<NpcInfo> npcs)
    {
        lock (_lock)
        {
            var alive = new HashSet<uint>();
            foreach (var n in npcs.Where(n => n is { Kind: NpcKind.Mob, IsDead: false }))
            {
                alive.Add(n.Wid);
                if (!_seen.TryGetValue(n.Wid, out var track))
                    _seen[n.Wid] = track = [];
                if (track.Count == 0 || track[track.Count - 1].Time < now)
                    track.Add((now, n.Position));
                track.RemoveAll(s => now - s.Time > Window);
            }
            foreach (var gone in _seen.Keys.Where(k => !alive.Contains(k)).ToList())
                _seen.Remove(gone);
        }
    }

    /// <summary>Скорость моба (по горизонтали и высоте), м/с; стоит или мало снимков — ноль.</summary>
    public Position Velocity(uint wid)
    {
        lock (_lock)
        {
            if (!_seen.TryGetValue(wid, out var track) || track.Count < 2)
                return default;
            var (t0, a) = track[0];
            var (t1, b) = track[track.Count - 1];
            var span = (float)(t1 - t0).TotalSeconds;
            if (t1 - t0 < MinSpan)
                return default;
            var v = new Position((b.X - a.X) / span, (b.Height - a.Height) / span, (b.Y - a.Y) / span);
            return Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Height * v.Height) < MinSpeed ? default : v;
        }
    }
}

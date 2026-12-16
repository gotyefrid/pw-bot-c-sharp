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

    /// <summary>Остановился — столько ещё помним, куда он шёл, с: мобы ходят перебежками, постоял и пошёл дальше туда же.</summary>
    public static readonly TimeSpan HeadingHold = TimeSpan.FromSeconds(3);

    // Снимки моба, его скорость сейчас, последняя ненулевая скорость и когда он в последний раз шёл
    private sealed class Track
    {
        public readonly List<(DateTime Time, Position At)> Seen = [];
        public Position Current;
        public Position Last;
        public DateTime LastMoving;
    }

    private readonly object _lock = new();
    private readonly Dictionary<uint, Track> _seen = [];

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
                    _seen[n.Wid] = track = new Track();
                var seen = track.Seen;
                if (seen.Count == 0 || seen[seen.Count - 1].Time < now)
                    seen.Add((now, n.Position));
                seen.RemoveAll(s => now - s.Time > Window);
                Update(track, now);
            }
            foreach (var gone in _seen.Keys.Where(k => !alive.Contains(k)).ToList())
                _seen.Remove(gone);
        }
    }

    /// <summary>Скорость моба (по горизонтали и высоте), м/с; стоит или мало снимков — ноль; остановился — прежняя до <see cref="HeadingHold"/>.</summary>
    public Position Velocity(uint wid)
    {
        lock (_lock)
            return _seen.TryGetValue(wid, out var track) ? track.Current : default;
    }

    private static void Update(Track track, DateTime now)
    {
        var raw = Speed(track.Seen[0], track.Seen[track.Seen.Count - 1]);
        // Идёт ли моб прямо сейчас — по последним 0,4 с: за окно скорость уже размазана, а между близкими снимками мельтешит
        var last = track.Seen[track.Seen.Count - 1];
        var from = track.Seen.FindLastIndex(s => last.Time - s.Time >= MinSpan);
        var step = from < 0 ? default : Speed(track.Seen[from], last);
        if (!IsZero(step))
        {
            // Пошёл: новая скорость сразу, даже если за окно она ещё мала
            track.Current = track.Last = IsZero(raw) ? step : raw;
            track.LastMoving = now;
        }
        else
            track.Current = !IsZero(track.Last) && now - track.LastMoving < HeadingHold ? track.Last : raw;
    }

    private static bool IsZero(Position v) => v is { X: 0, Y: 0, Height: 0 };

    // Скорость между снимками; ближе друг к другу по времени, чем MinSpan, или медленнее MinSpeed — ноль
    private static Position Speed((DateTime Time, Position At) from, (DateTime Time, Position At) to)
    {
        var span = (float)(to.Time - from.Time).TotalSeconds;
        if (to.Time - from.Time < MinSpan)
            return default;
        var (a, b) = (from.At, to.At);
        var v = new Position((b.X - a.X) / span, (b.Height - a.Height) / span, (b.Y - a.Y) / span);
        return Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Height * v.Height) < MinSpeed ? default : v;
    }
}

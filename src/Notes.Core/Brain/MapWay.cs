using System;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Переход между картами в автопути (<see cref="DriveWalk.To"/>): поведение говорит «точка на такой-то карте»
/// (<see cref="DriveOptions.Map"/>), а как туда попасть, решает автопуть. Перс на другой карте — сначала к двери этой карты на пути
/// туда (ящик переноса, <see cref="GameMaps.Door"/>): встал в ящик — игра сама переносит. Пока идём к двери, смена карты на её карту
/// «заказана» (<see cref="Expects"/>): бот не останавливается, водитель и сетка — уже новой карты. Одно на мозг
/// (<see cref="BrainContext.MapWay"/>).
/// </summary>
public sealed class MapWay(GameMaps maps)
{
    // Шли к двери не дольше этого назад — смена карты на её карту заказана (загрузка карты и экран загрузки — с запасом)
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(30);

    private int _to;
    private int _goal;
    private DateTime _at;
    private MapTransfer? _told;
    private int _lost;

    public static MapWay None { get; } = new(GameMaps.Empty);

    /// <summary>Карты клиента и ящики переноса.</summary>
    public GameMaps Maps => maps;

    /// <summary>
    /// Перс перешёл на карту <paramref name="map"/>, а автопуть только что вёл к двери на неё или к цели на ней — переход заказан. Цель —
    /// потому что дверь может высадить прямо в следующий ящик, и карту по дороге бот не увидит или не успеет на ней сходить.
    /// </summary>
    public bool Expects(int map, DateTime now) => (_to == map || _goal == map) && now - _at <= Hold;

    /// <summary>
    /// До карты <paramref name="map"/> отсюда есть дверь по уровню перса (или перс на ней, или его карта не прочитана). Нет — туда
    /// пускает NPC (Куб судьбы, арены…) или дверь с уровня выше: автопуть туда не поведёт.
    /// </summary>
    public bool Reaches(WorldState w, int map)
        => w.Map is not { } here || here.Id == map || maps.Door(here.Id, map, w.Host.Position, w.Host.Level) is not null;

    /// <summary>
    /// Ход к цели на карте <paramref name="map"/>: null — перс на ней (или карта перса не прочитана) — идти как обычно; иначе — к двери на
    /// пути туда (итог похода), пути туда нет — false и строка в лог.
    /// </summary>
    internal bool? Step(BrainContext c, int map, DriveOptions options, bool choose, bool teleport)
    {
        if (c.World.Map is not { } here || here.Id == map)
            return null;
        // Дверь с уровня выше перса — не путь: игра не перенесёт, перс стоял бы в ящике
        if (maps.Door(here.Id, map, c.World.Host.Position, c.World.Host.Level) is not { } door)
        {
            if (_lost != map)
            {
                _lost = map;
                c.Log.Warning($"К {options.What}: оно на карте {Name(map)}, а перехода туда отсюда ({here}) не знаю");
            }
            return false;
        }

        _lost = 0;
        (_to, _goal, _at) = (door.To, map, c.Now);
        var what = door.To == GameMaps.WorldId ? $"выходу из {Name(here.Id)}" : $"входу в {Name(door.To)}";
        if (_told != door)
        {
            _told = door;
            c.Log.Info($"К {options.What}: на карте {Name(map)} — иду к {what}");
        }
        // В ящик — к его середине, «дошёл» — внутри по земле (игра переносит, как только перс в ящике)
        return DriveWalk.To(c, door.Center, options with
        {
            Map = null, Reach = null, Near = null, Via = null, Land = false, Settle = false,
            Tolerance = Math.Max(1, Math.Min(door.Extents.X, door.Extents.Y) / 2), What = what,
        }, choose, teleport);
    }

    private string Name(int map) => maps.Name(map) ?? $"№{map}";
}

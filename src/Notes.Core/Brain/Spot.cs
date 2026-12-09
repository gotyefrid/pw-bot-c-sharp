using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Чем кончить путь над точкой.</summary>
public enum TripEnd
{
    /// <summary>Сесть на землю.</summary>
    Ground,
    /// <summary>Не садиться — зависнуть на высоте точки.</summary>
    Air,
    /// <summary>Сесть в воду и нырнуть до высоты точки.</summary>
    Water,
}

/// <summary>Куда добраться и чем кончить путь.</summary>
public readonly record struct Spot(Position Position, TripEnd End);

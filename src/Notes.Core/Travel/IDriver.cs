using System.Threading.Tasks;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Водитель для мозга (<see cref="Driver"/>; в тестах — подделка): поход к цели под номером, итог — в <see cref="State"/> с этим
/// номером (<see cref="DriveState.Trip"/>). Новый <see cref="Go"/> заменяет прежний поход.
/// </summary>
public interface IDriver
{
    DriveState State { get; }

    /// <summary>Идти к цели; номер похода — чтобы узнать свой итог и отпустить свой поход, а не чужой.</summary>
    int Go(Position goal, DriveOptions? options = null);

    /// <summary>Цель движется: новый путь, если сдвиг больше 3 м и с прошлого пути прошла 1 с (иначе — ничего); поход и номер те же.</summary>
    void MoveGoal(Position goal);

    /// <summary>Остановить: «стоять на месте».</summary>
    void Stop();

    /// <summary>
    /// Поход больше не нужен, а тело уже занято другим действием: кончить без команды «стоять» (она сбила бы каст), если
    /// <paramref name="trip"/> ещё текущий. После возврата водитель игре больше ничего не шлёт.
    /// </summary>
    void Release(int trip);

    /// <summary>
    /// Секунды от <paramref name="from"/> до <paramref name="to"/> пешком и лётом и длина дороги пешком, м, — без хода (поведение решает, лететь ли); не ждать в
    /// ходе мозга — проверять задачу в следующих. null — пути нет или не узнать. Путь, кончившийся не дальше <paramref name="reach"/>
    /// от цели (NPC — <see cref="Reach.Npc"/>, ресурс — <see cref="Reach.Gather"/>), — тоже до неё; 0 — только найденный до неё.
    /// </summary>
    Task<(float? Ground, float? Air, float? Road)> Estimate(Position from, Position to, float reach = 0);
}

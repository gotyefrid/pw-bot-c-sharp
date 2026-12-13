using System.Collections.Generic;
using System.Globalization;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Хранилище памяти автомата по RoleID. Файлы появятся позже; сейчас интерфейс
/// и in-memory реализация, чтобы оркестратор и тесты уже работали с днями.
/// </summary>
public interface IJadeStateStore
{
    /// <summary>Состояние роли на игровой день. Смена дня сбрасывает дневные отметки.</summary>
    JadeMemoryState Load(uint roleId, ulong dayKey);

    void Save(uint roleId, JadeMemoryState memory);

    void Remove(uint roleId);
}

/// <summary>Память автомата в памяти процесса. Ключ — только RoleID, как в 3.1.</summary>
public sealed class InMemoryJadeStateStore : IJadeStateStore
{
    private readonly Dictionary<uint, JadeMemoryState> _states = new();

    public JadeMemoryState Load(uint roleId, ulong dayKey)
    {
        string today = DayText(dayKey);
        if (!_states.TryGetValue(roleId, out JadeMemoryState? memory))
        {
            memory = new JadeMemoryState { DayKey = today };
            _states[roleId] = memory;
            return memory;
        }

        if (string.IsNullOrEmpty(memory.DayKey))
        {
            memory.DayKey = today;
            return memory;
        }

        if (memory.DayKey != today)
            StartNewDay(memory, dayKey);
        return memory;
    }

    public void Save(uint roleId, JadeMemoryState memory)
    {
        _states[roleId] = memory;
    }

    public void Remove(uint roleId)
    {
        _states.Remove(roleId);
    }

    /// <summary>
    /// Начало нового игрового дня: дневные отметки сбрасываются, вчерашняя
    /// сдача превращается в ожидание награды. остальное переживает ночь.
    /// </summary>
    public static void StartNewDay(JadeMemoryState memory, ulong dayKey)
    {
        string today = DayText(dayKey);
        bool rewardFromYesterday = !string.IsNullOrEmpty(memory.DeliveredDayKey) &&
                                   memory.DeliveredDayKey != today &&
                                   !memory.RewardClaimedToday;

        memory.DayKey = today;
        memory.CompletedDayKey = "";
        memory.RewardClaimedToday = false;
        memory.RewardExpected = rewardFromYesterday;
        memory.AcceptPending = false;
        memory.AcceptUnverified = 0;
        memory.AcceptedProvisional = false;
        memory.Reconciled = false;
        memory.DeliveryPending = false;
        memory.DeliveryBagBefore = 0;
        memory.DeliveryStartedAtMs = 0;
        memory.ClearRejects();
        memory.WrongMarketCats = 0;
        memory.Stage = Stage.Reconciling;
    }

    public static string DayText(ulong dayKey)
    {
        return dayKey.ToString(CultureInfo.InvariantCulture);
    }
}

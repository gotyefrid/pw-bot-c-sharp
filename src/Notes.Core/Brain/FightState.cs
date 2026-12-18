using System;
using System.Collections.Generic;
using Notes.Core.World;

namespace Notes.Core.Brain;

public enum FightPhase
{
    /// <summary>Боя нет — бой ищет цель.</summary>
    Idle,
    Fighting,
    /// <summary>Моб убит — подбираем лут вокруг места смерти.</summary>
    Looting,
}

/// <summary>Место смерти моба, где лут ещё не собран, и сколько подборов на нём уже потрачено.</summary>
public sealed class LootSpot(Position at, DateTime time)
{
    public Position At { get; } = at;
    public DateTime Time { get; } = time;
    public int Picks { get; set; }
}

/// <summary>
/// Общее состояние боя (<see cref="BrainContext.Fight"/>). Пишут бой (<see cref="CombatBehavior"/>) и лут (<see cref="LootBehavior"/>),
/// остальные поведения только читают — пет, копание, возврат ждут конца боя — или просят бросить бой (<see cref="Abort"/>:
/// уход от опасного моба). Так поведения не держат ссылок друг на друга: набор задаёт только их порядок.
/// </summary>
public sealed class FightState
{
    public FightPhase Phase { get; private set; }

    /// <summary>Идёт бой или лут.</summary>
    public bool Busy => Phase != FightPhase.Idle;

    /// <summary>Кого бьём (в бою) или кого убили (в луте); 0 — никого.</summary>
    public uint Mob { get; private set; }

    public string MobName { get; private set; } = "";

    /// <summary>
    /// Моба просит убить другое поведение (задания, <see cref="QuestBehavior"/>): бой «только защиты» бьёт и его, когда никто
    /// не нападает (напавшие — раньше). Перестали просить, а он нас не бьёт, — бой его бросает. 0 — никого. Бой и лут не сбрасывают.
    /// </summary>
    public uint Prey { get; set; }

    /// <summary>Заявки на бой: кого просят убить поведения-просители (<see cref="FightOrders"/>). Пусто — бьём только напавших.</summary>
    public FightOrders Orders { get; } = new();

    /// <summary>
    /// Моба из <see cref="Prey"/> первым берёт пет (просит сбор ресурсов: сторож у ресурса): бой сразу шлёт пету приказ, а перс не
    /// подходит и не бьёт, пока моб не взял в цель нас или пета (не дольше <see cref="CombatBehavior"/>.PetLeadLimit). Ставит и снимает
    /// тот же, кто просит. Без просьбы (<see cref="Prey"/> = 0) не действует.
    /// </summary>
    public bool PetLeads { get; set; }

    /// <summary>
    /// Мобы, которые отстали, а цель у них застряла на нас (клиент не узнал об отагре): уход (<see cref="EscapeBehavior"/>) кладёт их
    /// сюда, когда они 30 с не бьют, и убирает, когда моб снова ударил или сменил цель. Бой и поза в бою не считают их напавшими.
    /// </summary>
    public HashSet<uint> Shaken { get; } = [];

    /// <summary>
    /// Места смертей, где лут ещё не собран: последнее — только что убитый. Бой добавляет при каждом убийстве (и когда сразу
    /// напали и лут брошен), лут чистит, когда кончился сам.
    /// </summary>
    public List<LootSpot> LootSpots { get; } = [];

    /// <summary>Номер убийства: новый — новый лут (счёт попыток с нуля).</summary>
    public int Kill { get; private set; }

    public void Start(NpcInfo mob)
    {
        Phase = FightPhase.Fighting;
        Mob = mob.Wid;
        MobName = mob.Name;
    }

    public void Killed(Position at, DateTime now)
    {
        Phase = FightPhase.Looting;
        LootSpots.Add(new LootSpot(at, now));
        Kill++;
    }

    /// <summary>Бой или лут кончились или брошены — снова ищем цель.</summary>
    public void Abort()
    {
        Phase = FightPhase.Idle;
        Mob = 0;
    }
}

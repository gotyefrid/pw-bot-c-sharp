namespace Notes.Core.Brain;

/// <summary>Насколько важна заявка на бой: выше — бой берёт раньше (напавшие выше любых заявок, это правило самого боя).</summary>
public enum FightRank
{
    /// <summary>Свой моб проситель: цель задания, сторож у ресурса.</summary>
    Own,

    /// <summary>«Вместе в одного»: ассист главному — перебивает своего моба.</summary>
    Together,
}

/// <summary>
/// Заявка на бой: кто просит убить какого моба и как. Ставит и снимает только хозяин (<see cref="Owner"/>) на доске
/// <see cref="FightOrders"/>; бой её только читает.
/// </summary>
/// <param name="Owner">Кто просит (его <see cref="IBehavior.Name"/> идёт в лог: «просят: задания»).</param>
/// <param name="Wid">Кого бить — один моб.</param>
/// <param name="Rank">Важность.</param>
/// <param name="PetFirst">Пет идёт первым, перс ждёт вне агра (сторож у ресурса): бой шлёт пету приказ и не подходит, пока моб
/// не взял в цель нас или пета.</param>
public sealed record FightOrder(IBehavior Owner, uint Wid, FightRank Rank, bool PetFirst = false);

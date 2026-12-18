using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Насколько важна заявка на бой: выше — бой берёт раньше (напавшие выше любых заявок, это правило самого боя). Порядок значений —
/// и есть важность (<see cref="FightOrders"/> сортирует по числу): новый ранг вставлять осознанно, в нужное место по важности.
/// </summary>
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
/// <param name="Anchor">Предел погони: от какого места гнаться за мобом не дальше <paramref name="Radius"/>. null — предела нет.</param>
/// <param name="Radius">Предел погони, м (по прямой, с высотой); 0 — предела нет. Радиус берёт проситель из настроек своего режима.</param>
public sealed record FightOrder(IBehavior Owner, uint Wid, FightRank Rank, bool PetFirst = false, Position? Anchor = null, float Radius = 0)
{
    /// <summary>Моб, с которым бой уже идёт, уходит за предел погони на столько дальше радиуса — только тогда его отпускают (не дёргаемся на границе).</summary>
    public const float LeashMargin = 5f;

    /// <summary>
    /// Моб в точке <paramref name="mob"/> в пределе погони. <paramref name="chasing"/> — бой с этим мобом уже идёт: к радиусу прибавляется
    /// <see cref="LeashMargin"/>; нового моба берут строго в радиусе. Бой и проситель считают одним этим методом. Меряем моба, а не перса:
    /// перс подходит к нему на дальность удара, значит остаётся в том же круге. Нет предела — всегда да.
    /// </summary>
    public bool Covers(Position mob, bool chasing = false) => Anchor is not { } anchor || Radius <= 0 || anchor.DistanceTo(mob) <= Radius + (chasing ? LeashMargin : 0);
}

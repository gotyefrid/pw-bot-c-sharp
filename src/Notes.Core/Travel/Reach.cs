using System;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Подойти на дальность к объекту (<see cref="DriveOptions.Reach"/>): дальности действий, где встать пешком, в дальности ли уже и
/// на другом ли этаже цель. Дальность — по прямой с высотой.
/// </summary>
public static class Reach
{
    /// <summary>Подбор: подходим на столько, м.</summary>
    public const float Pickup = 2.5f;

    /// <summary>Копание: подходим на столько (сервер копает с ~4 м — замер), м.</summary>
    public const float Gather = 3.5f;

    /// <summary>Обычный удар: подбегаем на столько (игра бьёт с 3,7 м без оружия — замер), м.</summary>
    public const float Melee = 3f;

    /// <summary>
    /// Разговор с NPC: по прямой с высотой, без отдельного предела по высоте (сервер говорит с ~5 м — замер); «стоять» и «привет»
    /// можно одним ходом — ждать покоя (<see cref="DriveOptions.Settle"/>) не нужно, м.
    /// </summary>
    public const float Npc = 4.5f;

    /// <summary>
    /// Куда подходить пешком, чтобы заговорить: ближе дальности разговора (<see cref="Npc"/>), перс встаёт почти вплотную к NPC, но не
    /// упирается в него — вплотную водитель топчется. Сама дальность разговора остаётся <see cref="Npc"/>: если ближе не встать
    /// (NPC на помосте, тело не даёт сесть), говорим оттуда, откуда сервер слышит, м.
    /// </summary>
    public const float NpcApproach = 3f;

    /// <summary>Место встать — ближе дальности на столько: дошли — уже точно в ней, даже если цель чуть сдвинулась, м.</summary>
    public const float Margin = 0.5f;

    /// <summary>
    /// Пешком высоту не набрать: цель над или под нами (не на другом этаже — см. <see cref="OtherFloor"/>), а по горизонтали ближе
    /// этого — подошли, как могли, м.
    /// </summary>
    public const float UnderTarget = 1f;

    // Дальше этого этажи не сверяем: место цели не читаем ради одного ответа, м
    private const float FloorRange = 200f;

    // Цель стоит на полу, если он не дальше этого от её высоты, м (высоту цели задают и с запасом: «221» на площадке 221,82)
    private const float OnFloor = 1f;

    // Через сколько градусов пробовать места на круге вокруг цели
    private const int StandStep = 15;

    /// <summary>
    /// В дальности: по прямой с высотой; пешком (<paramref name="onFoot"/>: не в полёте и не в воде) под (над) целью — по
    /// горизонтали вплотную. Но не под (над) ней этажом ниже (выше): цель на мосту, а мы под ним (или наоборот) — до её пола дойти
    /// можно, значит, ещё не подошли (полы — по <paramref name="land"/>; без неё — по горизонтали).
    /// </summary>
    public static bool InReach(Position me, Position target, float reach, bool onFoot, Land? land = null)
        => me.DistanceTo(target) <= reach
           || onFoot && me.HorizontalDistanceTo(target) <= UnderTarget && !OtherFloor(land, me, target);

    /// <summary>
    /// Цель стоит на другом этаже, чем перс: пол цели (ближайший к её высоте, не дальше 1 м) и пол под персом расходятся больше шага,
    /// и один из них — модель (плита, мост). На рельефе — нет: гора под целью пешком не меняется, а летающий моб пола под собой не
    /// имеет. Местности нет или цель дальше 200 м — нет.
    /// </summary>
    public static bool OtherFloor(Land? land, Position me, Position target)
    {
        if (land is null || me.HorizontalDistanceTo(target) > FloorRange
            || land.FloorNear(target.X, target.Y, target.Height) is not { } theirs || Math.Abs(theirs.Height - target.Height) > OnFloor
            || land.FloorNear(me.X, me.Y, me.Height) is not { } mine)
            return false;
        return Math.Abs(theirs.Height - mine.Height) > HostBody.StepHeight && (theirs.Kind == FloorKind.Model || mine.Kind == FloorKind.Model);
    }

    /// <summary>
    /// Где встать пешком, чтобы до <paramref name="target"/> было <paramref name="distance"/> по прямой с высотой: на прямой от цели
    /// к персу, по горизонтали — сколько остаётся за вычетом разницы высот (цель выше на 8 м, дальность 19,5 — встать в 17,8 м
    /// по карте); выше дальности — под целью. Уже ближе — где стоим. С <paramref name="footing"/> — только где можно встать:
    /// там нельзя — ближайшее к прямой место на той же дальности. Круг мест — на этаже цели: его радиус — от её пола (цель на плите
    /// 1,4 м, дальность 2,5 — круг 2,5 м по плите, а не 2,1 м от земли), высота места — пол в нём, ближайший к цели.
    /// </summary>
    /// <param name="footing">Можно ли встать в (x; y): высота пола или null (<see cref="Land.FootingNear"/> — на этаже цели); null — не проверяем.</param>
    public static Position Stand(Position me, Position target, float distance, Func<float, float, float?>? footing = null)
    {
        var flat = Flat(distance, target.Height - me.Height);
        var away = me.HorizontalDistanceTo(target);
        if (away <= flat)
            return me;
        var part = flat / away;
        // Высота — перса: по земле её выбирает земля (и путь, и команда «напрямик» меряют по горизонтали)
        var line = new Position(target.X + (me.X - target.X) * part, me.Height, target.Y + (me.Y - target.Y) * part);
        if (footing is null)
            return line;

        // Встать можно не везде: вода, камень, дом, дерево, крутой склон. Ищем на той же дальности от цели — сначала на прямой к персу,
        // потом всё дальше от неё в обе стороны (ближе к персу — раньше), до четверти круга: дальше — уже за целью, мимо неё
        var toMe = Math.Atan2(me.Y - target.Y, me.X - target.X);
        // Радиус — от пола цели: стоять будем на нём, если можно (под целью встать нельзя — от нашей высоты, как без полов)
        var ring = footing(target.X, target.Y) is { } floor ? Flat(distance, target.Height - floor) : flat;
        for (var step = 0; step <= 90 / StandStep; step++)
            foreach (var side in step == 0 ? [0] : new[] { 1, -1 })
                if (Foot(target, toMe + side * step * StandStep * Math.PI / 180, ring, distance, footing) is { } foot)
                    return foot;
        // Встать негде — на прямой: путь подойдёт, как сможет
        return line;
    }

    // По горизонтали до цели, чтобы по прямой было distance при разнице высот dh; выше дальности — 0 (под целью)
    private static float Flat(float distance, float dh) => (float)Math.Sqrt(Math.Max(0f, distance * distance - dh * dh));

    // Место на круге вокруг цели в сторону angle, если там можно встать; радиус — по высоте пола в самом месте (на склоне и на плите
    // у цели круг другой)
    private static Position? Foot(Position target, double angle, float flat, float distance, Func<float, float, float?> footing)
    {
        float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
        if (footing(target.X + flat * cos, target.Y + flat * sin) is not { } ground)
            return null;
        var exact = Flat(distance, target.Height - ground);
        if (Math.Abs(exact - flat) > 0.3f)
        {
            if (footing(target.X + exact * cos, target.Y + exact * sin) is not { } there)
                return null;
            (flat, ground) = (exact, there);
        }
        return new Position(target.X + flat * cos, ground, target.Y + flat * sin);
    }
}

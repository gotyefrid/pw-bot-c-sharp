using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

public enum RideStep
{
    /// <summary>Идём к мастеру или говорим с ним: ход занят.</summary>
    Going,
    /// <summary>Перенесло: перс у точки.</summary>
    Done,
    /// <summary>Не вышло (мастера нет, отказал, напали): дальше пешком; причина — в логе.</summary>
    Abandoned,
}

/// <summary>
/// Телепорт по дороге к дальней цели (автопуть <see cref="WayTeleport"/>, дальние походы <see cref="Trip"/>): раз решить, быстрее ли через
/// мастера (<see cref="TeleportPlan.Choose"/>: открытые точки, мастера из <see cref="BrainContext.Masters"/> — и за краем снимка),
/// дойти до мастера водителем, попросить точку (<see cref="NpcDeal"/>). Не вышло — мастера нет на месте или отказал: он (точка) в
/// списке «больше не просим», дальше пешком. Разговор не начался (не долетел, окно не открылось) — не отказ: мастер рядом ответить
/// обязан, это задержка — просим его же снова. Мастера в списке «нет на месте» и отказавшие точки живут, пока жив этот объект.
/// </summary>
public sealed class TeleportRide
{
    // После телепорта перс у точки ближе этого, м (как у агента)
    private const float AtPoint = 20f;
    // Мастер стоит не точно на месте из файла: ищем его в снимке не дальше, м; дошли ближе Arrived, а его нет — мастера там нет
    private const float MasterSearch = 30f;
    private const float Arrived = 8f;
    // К мастеру водитель не довёл столько раз — его нет для нас
    private const int WalkFails = 3;

    /// <summary>
    /// Точку, куда мастер не перенёс, столько не просим. Отказ бывает и сбоем (лаг): на ферме, что идёт часами,
    /// рабочую точку навсегда не терять; отказ настоящий — лишний крюк к мастеру не чаще раза в полчаса.
    /// </summary>
    public static readonly TimeSpan RefuseFor = TimeSpan.FromMinutes(30);

    // Точка → до какого времени её не просим
    private readonly Dictionary<int, DateTime> _refused = [];
    private readonly HashSet<int> _noMaster = [];
    private TeleportChoice? _choice;
    // Решаем (Begin): секунды до мастеров (tid) по оценке водителя; оценка, которая считается, — к кому и с каких пор
    private readonly Dictionary<int, float> _toMasters = [];
    private (int Tid, Task<(float? Ground, float? Air, float? Road)> Estimate, DateTime Since)? _masterEstimate;
    // Откуда решаем и когда спрашивали в последний раз: решение брошено (напали, цель сменилась, бот стоял) или перс сдвинулся —
    // оценки до мастеров от старого места не годятся, считаем заново
    private (Position At, DateTime Last)? _asking;
    private const float AskMoved = 5f;
    private static readonly TimeSpan AskGap = TimeSpan.FromSeconds(2);
    // Оценка до мастера дольше этого (сетка там грузится) — верим прямой
    private static readonly TimeSpan MasterEstimateWait = TimeSpan.FromSeconds(5);
    private NpcDeal? _deal;
    // Говорим с мастером: с каких пор (null — ещё не начинали) и когда снова, если разговор не вышел
    private static readonly TimeSpan TalkPause = TimeSpan.FromSeconds(5);
    private DateTime? _silentSince;
    private DateTime _talkAt;
    private int _walkFails;

    /// <summary>Телепорт выбран и ещё не кончился (идём к мастеру, говорим с ним).</summary>
    public bool Active => _choice is not null;

    /// <summary>Последний телепорт был до пересадки: у точки решить ещё раз (<see cref="Begin"/>) — к тамошнему мастеру.</summary>
    public bool More { get; private set; }

    /// <summary>Мастер молчал дольше срока похода: к этой цели — своим ходом, но ни он, ни точка не отложены.</summary>
    public bool TimedOut { get; private set; }

    /// <summary>Где мастер, к которому идём (по файлу клиента); null — телепорт не выбран.</summary>
    public Position? MasterAt => _choice?.Master.At;

    /// <summary>Говорим с мастером: окно NPC — наше, его не трогают.</summary>
    public bool Talking => _deal is not null;

    /// <summary>
    /// С мастером уже заговорили, и поездка не кончена — в том числе пауза перед новой попыткой: он может ответить позже всех «приветов»,
    /// и окно, которое откроется, — наше.
    /// </summary>
    public bool Asked => _choice is not null && _silentSince is not null;

    /// <summary>Что делали на последнем шаге («телепорт в «Точка» — Мастер»); null — телепорт ещё не шёл.</summary>
    public string? Status { get; private set; }

    /// <summary>Телепорт вообще можно: мастера известны мозгу и включено «Телепорт в дальнем пути».</summary>
    public static bool Allowed(BrainContext c) => c.Masters is not null && c.Settings.Walk.Teleport;

    /// <summary>Перенос, который быстрее выбранного на последнем <see cref="Begin"/>; null — такого нет.</summary>
    public JumpChoice? Jump { get; private set; }

    /// <summary>
    /// Решить: телепорт или пешком (строка в лог с <paramref name="what"/>). null — водитель ещё считает путь «своим ходом»:
    /// спросить на следующем ходу; true — телепорт выбран (дальше <see cref="Step"/>); false — пешком.
    /// </summary>
    /// <param name="useFlight">Как пойдёт перс своим ходом: см. <see cref="FlightChoice.Seconds"/>.</param>
    /// <param name="ways">Переносы, готовые сейчас: выгоднее обычного пути — в <see cref="Jump"/> (что с ним делать, решает <see cref="WayTeleport"/>).</param>
    public bool? Begin(BrainContext c, Position goal, string what, bool? useFlight = null, IReadOnlyList<JumpWay>? ways = null)
    {
        Jump = null;
        var w = c.World;
        if (_asking is not { } asking || asking.At.HorizontalDistanceTo(w.Host.Position) > AskMoved || c.Now - asking.Last > AskGap)
        {
            Forget();
            asking = (w.Host.Position, c.Now);
        }
        _asking = asking with { Last = c.Now };
        var masters = Allowed(c) ? c.Masters!(w).Where(m => !_noMaster.Contains(m.Tid)).ToList() : [];
        // Без телепорта — время по оценке водителя (пешком или лётом); пока считает — ждём
        float? direct = null;
        if ((masters.Count > 0 || ways is { Count: > 0 }) && !c.Flight.Seconds(c, goal, out direct, useFlight))
            return null;
        // Плечи — как пойдёт перс: летит (или полетит) — по воздуху
        var (fly, flyFrom) = c.Flight.Leg(c, useFlight);
        var refused = _refused.Where(r => c.Now < r.Value).Select(r => r.Key).ToList();
        TeleportChoice? choice;
        string why;
        // Плечо к выбранному мастеру — по оценке водителя, а не по прямой: долгий (мастер на плато над ущельем, 316 м по прямой — больше
        // 2 км в обход) — выбор заново (другой мастер или своим ходом). Пока водитель считает — спросить на следующем ходу
        while ((choice = TeleportPlan.Choose(w.Host.Position, goal, masters, w.Host.Money, w.Host.RunSpeed ?? NavCosts.RunSpeed, refused,
                   out why, w.OpenWaypoints, direct, fly, _toMasters, w.Map?.Id, flyFrom)) is { } picked && !_toMasters.ContainsKey(picked.Master.Tid))
        {
            if (!ToMaster(c, picked.Master, out var seconds))
                return null;
            _toMasters[picked.Master.Tid] = seconds;
        }
        Forget();
        c.Log.Info($"{what} — {(Allowed(c) ? why : "своим ходом: «Телепорт в дальнем пути» выключен")}");
        if (ways is { Count: > 0 })
            Jump = TeleportPlan.ChooseJump(goal, ways, choice?.Seconds ?? direct ?? TeleportPlan.StraightLeg(w.Host.Position, goal, w.Host.RunSpeed ?? NavCosts.RunSpeed, fly, flyFrom),
                masters, w.Host.Money, w.Host.RunSpeed ?? NavCosts.RunSpeed, refused, w.OpenWaypoints, fly, w.Map?.Id, flyFrom);
        _choice = choice;
        (More, TimedOut, _silentSince) = (false, false, null);
        return choice is not null;
    }

    /// <summary>
    /// Быстрейшее из мест (на карте перса): путь своим ходом, через мастера (с пересадкой) или переносом — те же, из которых потом выберет
    /// <see cref="Begin"/>, но по прямой, без водителя: оценка сразу и недорогая, спрашивать раз на поход. Место, до которого быстрее телепортом или переносом, берём, только если оно
    /// быстрее ближнего своим ходом настолько же, насколько телепорт должен быть быстрее пешего пути (<see cref="TeleportPlan.MinGain"/>).
    /// </summary>
    /// <param name="from">Откуда; null — от перса.</param>
    /// <param name="ways">Переносы, готовые сейчас, к этому месту.</param>
    public (Position At, float Seconds) Quickest(BrainContext c, IReadOnlyList<Position> places, Func<Position, IReadOnlyList<JumpWay>> ways, Position? from = null)
    {
        var w = c.World;
        var masters = Allowed(c) ? c.Masters!(w).Where(m => !_noMaster.Contains(m.Tid)).ToList() : [];
        var (fly, flyFrom) = c.Flight.Leg(c);
        var run = w.Host.RunSpeed ?? NavCosts.RunSpeed;
        var refused = _refused.Where(r => c.Now < r.Value).Select(r => r.Key).ToList();
        var here = from ?? w.Host.Position;
        var own = Best(p => TeleportPlan.StraightLeg(here, p, run, fly, flyFrom))!.Value;
        var usual = Best(p => TeleportPlan.Choose(here, p, masters, w.Host.Money, run, refused, out _, w.OpenWaypoints, own.Seconds, fly,
            map: w.Map?.Id, flyFrom: flyFrom)?.Seconds) ?? own;
        return Best(p => TeleportPlan.ChooseJump(p, ways(p), usual.Seconds, masters, w.Host.Money, run, refused, w.OpenWaypoints, fly, w.Map?.Id, flyFrom)?.Seconds) ?? usual;

        // Быстрейшее из мест, куда так добраться стоит
        (Position At, float Seconds)? Best(Func<Position, float?> seconds)
            => places.Select(p => (At: p, Seconds: seconds(p))).Where(p => p.Seconds is not null).OrderBy(p => p.Seconds)
                .Select(p => ((Position, float)?)(p.At, p.Seconds!.Value)).FirstOrDefault();
    }

    // Время до мастера по оценке водителя (к нему ведёт DriveWalk.To — пешком или лётом по «Использовать полёт», и в дальнем походе): false — ещё считает. Оценки нет (водителя нет, сетка
    // грузится, пути не нашёл), упала или считается дольше MasterEstimateWait — плечо по прямой, как раньше: недостижимого мастера
    // отсеет поход к нему (WalkFails)
    private bool ToMaster(BrainContext c, TeleportMaster master, out float seconds)
    {
        seconds = 0;
        if (_masterEstimate is not { } asked || asked.Tid != master.Tid)
        {
            if (c.Executor.Control.Driver?.Estimate(c.World.Host.Position, master.At, Reach.Npc) is not { } estimate)
                return Straight(out seconds);
            _masterEstimate = asked = (master.Tid, estimate, c.Now);
        }
        if (!asked.Estimate.IsCompleted)
            return c.Now - asked.Since >= MasterEstimateWait && Straight(out seconds);
        if (asked.Estimate.Status != TaskStatus.RanToCompletion)
            return Straight(out seconds);
        if (c.Flight.Own(c, master.At, asked.Estimate.Result) is not { } known)
            return Straight(out seconds);
        seconds = known;
        return true;

        bool Straight(out float s)
        {
            var (fly, from) = c.Flight.Leg(c);
            s = TeleportPlan.StraightLeg(c.World.Host.Position, master.At, c.World.Host.RunSpeed ?? NavCosts.RunSpeed, fly, from);
            return true;
        }
    }

    /// <summary>Шаг телепорта: к мастеру, просьба точки, ждать перса у точки.</summary>
    public RideStep Step(BrainContext c)
    {
        var (master, point) = (_choice!.Master, _choice.Point);
        Status = $"телепорт в «{point.Name}» — {master.Name}";
        // Просьба ушла, а перенесло позже, чем её ждали: мастер «пропал», но мы уже у точки
        if (_deal is null && _silentSince is not null && c.World.Host.Position.HorizontalDistanceTo(point.Position) <= AtPoint)
        {
            c.Log.Info($"Телепорт в «{point.Name}» ✓ (с опозданием)");
            return Ridden();
        }
        // Срок — как у обычного похода: мастер молчит или виден, но до него не дойти
        if (_silentSince is { } silent && c.Now - silent >= DriveAction.DefaultTimeout)
        {
            c.Log.Warning($"Телепорт в «{point.Name}»: не вышло поговорить с {master.Name} за {(c.Now - silent).TotalMinutes:0} мин — иду своим ходом");
            TimedOut = true;
            return Stop(c, closeWindow: true);
        }
        if (_deal is null)
        {
            if (_silentSince is not null && c.Now < _talkAt)
                return RideStep.Going;
            var w = c.World;
            var npc = w.Npcs.Where(n => n.Tid == master.Tid && !n.IsDead && n.Position.HorizontalDistanceTo(master.At) <= MasterSearch)
                .OrderBy(n => n.Offset.Direct).FirstOrDefault();
            if (npc is null)
            {
                if (_walkFails >= WalkFails)
                    return Abandon(c, $"к {master.Name} не дойти — иду пешком", master);
                if (w.Host.Position.HorizontalDistanceTo(master.At) > Arrived)
                {
                    DriveWalk.To(c, master.At, new DriveOptions { Reach = Reach.NpcApproach, Near = master.At, What = master.Name }, teleport: false);
                    return RideStep.Going;
                }
                // Уже видели его в этом походе — моргнул снимок
                if (_silentSince is not null)
                    return RideStep.Going;
                return Abandon(c, $"{master.Name} у места из файла клиента нет — иду пешком", master);
            }
            DriveWalk.Forget(c);
            _silentSince ??= c.Now;
            // Номер строки — из списка видимого мастера (у мастера по файлу он тот же)
            var p = npc.Teleports?.FirstOrDefault(t => t.Id == point.Id) ?? point;
            _deal = new NpcDeal(npc.Tid, p.Id, $"телепорт в «{p.Name}»", () => new NpcTeleportAction(p.Index, p.Name),
                s => s.Host.Position.HorizontalDistanceTo(p.Position) <= AtPoint, $"Телепорт в «{p.Name}» ✓", $"телепортировал в «{p.Name}»");
        }

        switch (_deal.Tick(c))
        {
            case DealStep.Going:
                return RideStep.Going;
            case DealStep.Failed when _deal.Refusals < NpcDeal.Tries:
                c.Say("teleport-silent", $"Телепорт в «{point.Name}»: разговор с {master.Name} не начался ({_deal.Failed}), "
                                         + $"уже {(c.Now - _silentSince.Value).TotalSeconds:0} с — прошу снова", LogLevel.Warning);
                (_deal, _talkAt) = (null, c.Now + TalkPause);
                return RideStep.Going;
            case DealStep.Failed:
                c.Log.Warning($"Телепорт в «{point.Name}» не вышел ({_deal.Failed}) — {RefuseFor.TotalMinutes:0} мин её не прошу, иду пешком");
                _refused[point.Id] = c.Now + RefuseFor;
                // NpcDeal сам закрыл окно мастера
                return Stop(c, closeWindow: false);
        }
        return Ridden();
    }

    // Перс у точки
    private RideStep Ridden()
    {
        More = _choice!.Then is not null;
        (_choice, _deal, _walkFails) = (null, null, 0);
        return RideStep.Done;
    }

    /// <summary>Итог своего хода: водитель не довёл к мастеру — считаем (после <see cref="WalkFails"/> раз мастера для нас нет).</summary>
    public void OnOutcome(ActionOutcome outcome)
    {
        if (_choice is not null && _deal is null && outcome.Action is DriveAction
            && outcome.Status is not (ActionStatus.Confirmed or ActionStatus.Cancelled))
            _walkFails++;
    }

    /// <summary>Бросить телепорт (напали, поход отменён, погиб): водитель встаёт, окно мастера закрыто (у живого); дальше пешком.</summary>
    /// <param name="then">Что дальше — для лога.</param>
    public RideStep Abort(BrainContext c, string why, string then = "иду пешком")
    {
        c.Log.Info($"Телепорт: {why} — {then}");
        return Stop(c, closeWindow: !c.World.Host.IsDead);
    }

    /// <summary>Выбранное не начинать: вместо него — перенос.</summary>
    public void Forgo() => _choice = null;

    public void Reset()
    {
        (_choice, _deal, _walkFails, Status, More) = (null, null, 0, null, false);
        _refused.Clear();
        _noMaster.Clear();
        Forget();
    }

    // Оценки решения — забыть (решили, бросили, сброс)
    private void Forget()
    {
        _toMasters.Clear();
        (_masterEstimate, _asking) = (null, null);
    }

    private RideStep Abandon(BrainContext c, string why, TeleportMaster master)
    {
        c.Log.Warning($"Телепорт: {why}");
        _noMaster.Add(master.Tid);
        return Stop(c, closeWindow: false);
    }

    private RideStep Stop(BrainContext c, bool closeWindow)
    {
        DriveWalk.Forget(c);
        if (closeWindow && Asked)
            c.Send(new NpcDialogCloseAction());
        (_choice, _deal, _walkFails) = (null, null, 0);
        return RideStep.Abandoned;
    }
}

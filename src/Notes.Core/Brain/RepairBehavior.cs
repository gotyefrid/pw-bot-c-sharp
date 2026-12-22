using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// «Ремонтировать снаряжение» (<see cref="Settings.RepairSettings"/>): самая поношенная надетая вещь ниже порога прочности
/// (<see cref="WornPercent"/>) — починить всё.
/// <list type="bullet">
/// <item>Из сумки (<see cref="Settings.RepairSettings.FromBag"/>, сервер умеет — <see cref="Capability.RemoteRepair"/>): открыть
/// лавку кнопкой сумки, «Починить всё», закрыть лавку, как крестиком. Без открытой лавки сервер не чинит: «Служба недоступна».
/// Не починилось — бьём дальше и пробуем снова: через <see cref="Retry"/>, потом вдвое реже, но не реже <see cref="RetryMax"/>.</item>
/// <item>У NPC: долететь до места, где он стоял, когда его выбрали (<see cref="Trip"/> на высоте ремонта, даже рядом, и сесть; без
/// полётника — пешком), подойти почти вплотную (<see cref="Reach.NpcApproach"/> по прямой с высотой — водитель встаёт там и
/// останавливается), сразу заговорить, «Починить всё», закрыть окно и лететь обратно в центр фарма (<c>home</c>).</item>
/// </list>
/// Начинает, когда боя нет и никто не занят многоходовым делом (слив опыта, возвращение после смерти); пора сливать опыт — слив
/// первым. К NPC не попасть (NPC не выбран, далеко, не нашёлся) — пишет в лог и до следующего «Старт» не пробует. У NPC окно не
/// открылось или после «Починить всё» всё ещё поношено (сервер: «Служба недоступна» — разговор не начался) — закрыть окно и заговорить
/// снова через <see cref="NpcRetryPause"/>, всего <see cref="NpcTries"/> раза; не вышло — бот стоп и Telegram: фармить с ломающимися
/// вещами нельзя.
/// Стоит раньше перелёта при «Старт»: поношено — сначала к NPC, а оттуда уже на фарм.
/// </summary>
/// <param name="home">Куда лететь обратно после ремонта у NPC; null в ответе — остаться у NPC.</param>
/// <param name="repairNpc">Какой NPC чинит: его выбирает режим (фарм и обход — из настроек, <see cref="Settings.RepairSettings.Npc"/>);
/// null в ответе — «не выбран NPC для ремонта».</param>
/// <param name="bagOnly">Только из сумки, к NPC не летим (задания: ремонт на месте, между делами); сервер из сумки не умеет — молчим.</param>
public sealed class RepairBehavior(Func<BrainContext, Spot?> home, Func<BrainContext, Settings.RepairNpc?> repairNpc, bool bagOnly = false)
    : IBehavior, IMultiStepBehavior
{
    // NPC ищем у места, где он стоял, когда выбрали
    private const float NpcSearch = 30f;
    // Подошли, а до NPC дальше дальности разговора на столько — ближе не встать (крыша над ним, обрыв): не говорим
    private const float TalkSlack = 1f;
    // Лавку из сумки — после секунды покоя: сразу после бега сервер отвечает «Выполняется другая операция»
    public static readonly TimeSpan Calm = TimeSpan.FromSeconds(1);
    // Окно NPC или лавки открывает ответ сервера (замер: 0,2–0,7 с после «привет»)
    public static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(1);
    // Прочность в памяти обновляет ответ сервера на ремонт
    public static readonly TimeSpan RepairWait = TimeSpan.FromSeconds(3);
    // Из сумки не починилось — снова через столько, потом вдвое дольше, но не дольше RetryMax
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan RetryMax = TimeSpan.FromMinutes(1);
    // Канал чата, в который сервер пишет отказы («Служба недоступна», «Выполняется другая операция»)
    private const int ServerChannel = 10;
    // У NPC: окно разговора ждём столько (ответ сервера на «привет»); не открылось или не починилось — заговорить снова через паузу,
    // всего попыток
    public static readonly TimeSpan HelloWait = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan NpcRetryPause = TimeSpan.FromSeconds(5);
    public const int NpcTries = 3;
    // NpcTries не вышли, а прочность ещё не ниже StopBelow % (порог подняли) и не «нет денег» — фармить дальше и снова через
    // NpcRetryLater, каждая следующая серия — вдвое дольше, не больше NpcRetryLaterMax
    public const double StopBelow = 10;
    public static readonly TimeSpan NpcRetryLater = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan NpcRetryLaterMax = TimeSpan.FromMinutes(60);

    private enum Stage { Idle, ToNpc, Approach, Hello, Repair, Close, Back }

    private Stage _stage;
    private bool _fromBag;
    private bool _gaveUp;
    private Trip? _trip;
    // Подход к NPC на дальность разговора: поход и его итог (true — дошёл, false — нет, причина в _approachFailed)
    private DriveAction? _approach;
    private bool? _approached;
    private string? _approachFailed;
    private DateTime? _calmSince;
    private DateTime _stageAt;
    // Из сумки: когда пробовать снова и сколько раз подряд не вышло
    private DateTime? _retryAt;
    private int _failures;
    // У NPC: попытка (с 0) и «заговорить снова» не раньше _againAt
    private int _tries;
    private int _laterRounds;
    private bool _again;
    private DateTime? _againAt;
    // Последнее сообщение чата до ремонта: ответ сервера — после него
    private int _chatSeen;

    public string Name => "ремонт";
    public string? Status { get; private set; }
    public string? InMiddle => _stage == Stage.Idle ? null : "ремонт";

    /// <summary>Прочность самой поношенной надетой вещи, % (вещи «не чинится» не в счёт); null — прочность не знаем.</summary>
    public static double? WornPercent(WorldState w)
    {
        var gear = w.Equipment.Where(i => i.MaxDurability > 0 && !i.NoRepair).ToList();
        return gear.Count == 0 ? null : gear.Min(i => 100.0 * i.Durability / i.MaxDurability);
    }

    public bool Tick(BrainContext c)
    {
        Status = null;
        return _stage switch
        {
            Stage.Idle => Start(c),
            Stage.ToNpc => Fly(c),
            Stage.Approach => Approach(c),
            Stage.Hello => Hello(c),
            Stage.Repair => Repair(c),
            Stage.Close => Close(c),
            _ => Back(c),
        };
    }

    private bool Start(BrainContext c)
    {
        var s = c.Settings.Repair;
        var w = c.World;
        if (!s.Enabled || _gaveUp || _retryAt > c.Now || c.InMiddle is not null || c.Fight.Busy || c.Aggressor is not null
            || ExpDrainBehavior.Due(c) || WornPercent(w) is not { } worn || worn >= s.BelowPercent)
        {
            _calmSince = null;
            return false;
        }

        _fromBag = (s.FromBag || bagOnly) && c.Runner.Capabilities.Has(Capability.RemoteRepair);
        // Задания говорят с NPC — лавку из сумки не открываем: окно разговора перебьётся, сервер ответит «Выполняется другая операция»
        if (!_fromBag && bagOnly || _fromBag && w.NpcDialogOpen == true)
        {
            _calmSince = null;
            return false;
        }
        if (!_fromBag && c.Runner.Capabilities.WhyNot(Capability.Repair) is { } why)
            return GiveUp(c, $"чинить не умею ({why})");

        if (_fromBag)
        {
            if (!Calmed(c))
                return true;
            _chatSeen = LastChat(w);
            if (c.Send(new OpenShopAction()) is not SubmitStatus.Sent and var status)
                return BagFailed(c, $"лавка не открылась ({status})", close: false);
            c.Log.Info($"Прочность {worn:0} % — открываю лавку и чиню");
            return Next(c, Stage.Hello, "ремонт: открываю лавку");
        }

        if (s.Npc is not { } npc)
            return GiveUp(c, "не выбран NPC для ремонта");
        var distance = w.Host.Position.HorizontalDistanceTo(npc.Position);

        _chatSeen = LastChat(w);
        (_approach, _approached, _approachFailed) = (null, null, null);
        (_tries, _again, _againAt) = (0, false, null);
        _stage = Stage.ToNpc;
        // Уже у NPC на его этаже — перелёт ни к чему, сразу подойти
        if (Trip.There(c, new Spot(npc.Position, TripEnd.Ground)))
            return Next(c, Stage.Approach, $"ремонт: иду к {npc.Name}");
        // Всегда перелётом, как бы близко ни был: пешком по прямой — в дом, в гору, под обрыв; полётника нет — поход сам идёт пешком
        _trip = new Trip(c, new Spot(npc.Position, TripEnd.Ground), s.FlightHeight * 10, what: npc.Name);
        c.Log.Info($"Прочность {worn:0} % — {(_trip.Walking ? "иду" : "лечу")} чинить к {npc.Name} ({distance:0} м)");
        return Fly(c);
    }

    private bool Fly(BrainContext c)
    {
        var npc = repairNpc(c);
        Status = $"ремонт: {(_trip!.Walking ? "иду" : "лечу")} к {npc?.Name}, {c.World.Host.Position.HorizontalDistanceTo(_trip.To):0} м";
        // Уже в дальности разговора — дальше не нужно: на PWC тело NPC не читается, перс висит у него на голове (h +3,4) и сесть
        // не может — «сесть у него» застревало до отказа
        if (npc is not null && c.World.Host.Position.DistanceTo(npc.Position) <= Travel.Reach.Npc)
        {
            _trip.Cancel(c);
            _trip = null;
            return Next(c, Stage.Approach, $"ремонт: иду к {npc.Name}");
        }
        switch (_trip.Step(c))
        {
            case TripStep.Going:
                return true;
            case TripStep.Arrived:
                _trip = null;
                return Next(c, Stage.Approach, $"ремонт: иду к {npc?.Name}");
            default:
                var failed = _trip.Failed;
                _trip = null;
                return GiveUp(c, $"не добрался до {npc?.Name}: {failed}");
        }
    }

    // У места: найти NPC (тот же вид, ближе всех к месту), подойти на дальность разговора и сразу заговорить: «стоять» и «привет»
    // игра принимает одним ходом
    private bool Approach(BrainContext c)
    {
        var w = c.World;
        if (c.Mine.Count > 0)
        {
            Status = "ремонт: иду к NPC";
            return true;
        }
        if (_againAt > c.Now)
        {
            Status = "ремонт: заговорю снова";
            return true;
        }
        if (repairNpc(c) is not { } saved)
            return GiveUp(c, "не выбран NPC для ремонта");

        var npc = w.Npcs.Where(n => n.Kind == NpcKind.Npc && saved.Is(n) && n.Position.HorizontalDistanceTo(saved.Position) <= NpcSearch)
            .OrderBy(n => n.Offset.Horizontal).FirstOrDefault();
        if (npc is null)
            return GiveUp(c, $"{saved.Name} на месте нет");
        if (_approachFailed is { } why)
            return GiveUp(c, $"не подошёл к {saved.Name}: {why}");

        if (_approached != true)
        {
            _approach = new DriveAction(npc.Position, new DriveOptions
            {
                Reach = Travel.Reach.NpcApproach, Near = npc.Position, What = saved.Name,
                Air = w.Host.Flying == true ? new AirCosts() : null, Costs = DriveWalk.Costs(c),
            });
            c.Submit(_approach);
            Status = $"ремонт: иду к {saved.Name}";
            return true;
        }

        // Ближе не встать (на крыше над ним, под обрывом): из такой дали сервер говорить не даст
        var away = w.Host.Position.DistanceTo(npc.Position);
        if (away > Travel.Reach.Npc + TalkSlack)
            return GiveUp(c, $"{saved.Name} в {away:0} м — ближе не подойти");
        if (c.HelloTooEarly || c.Send(new NpcHelloAction(npc.Wid)) != SubmitStatus.Sent)
            return true;
        return Next(c, Stage.Hello, $"ремонт: говорю с {saved.Name}");
    }

    // Окно NPC или лавки открылось — «Починить всё»
    private bool Hello(BrainContext c)
    {
        Status = "ремонт: жду окно";
        // У NPC «Починить всё» — только при открытом окне разговора: без него сервер отвечает «Служба недоступна». Окно не читается —
        // по времени
        if (!_fromBag && c.World.NpcDialogOpen is { } open)
        {
            if (!open)
                return c.Now - _stageAt < HelloWait || NpcFailed(c, "окно NPC не открылось");
        }
        else if (c.Now - _stageAt < OpenWait)
            return true;
        // Ответ сервера в чате — после этой попытки
        if (!_fromBag)
            _chatSeen = LastChat(c.World);
        if (c.Send(new RepairAllAction()) is not SubmitStatus.Sent and var status && _fromBag)
            return BagFailed(c, $"«Починить всё» не ушло ({status})", close: true);
        return Next(c, Stage.Repair, "ремонт: чиню");
    }

    // Прочность восстановилась (или вышло время) — закрыть окно
    private bool Repair(BrainContext c)
    {
        Status = "ремонт: чиню";
        var repaired = WornPercent(c.World) is not { } worn || worn >= c.Settings.Repair.BelowPercent;
        if (!repaired && c.Now - _stageAt < RepairWait)
            return true;

        if (repaired)
        {
            c.Log.Info("Починил");
            (_failures, _retryAt, _tries, _laterRounds) = (0, null, 0, 0);
        }
        else if (_fromBag)
            return BagFailed(c, $"после «Починить всё» прочность не выросла{ServerSaid(c)}", close: true);
        else
            return NpcFailed(c, $"после «Починить всё» прочность не выросла{ServerSaid(c)}");
        return Next(c, Stage.Close, "ремонт: закрываю окно");
    }

    // Окно NPC — как кнопкой «Назад»; лавку — как крестиком. Лавку закрываем один раз: не ушло — она просто остаётся открытой
    private bool Close(BrainContext c)
    {
        Status = "ремонт: закрываю окно";
        if (_fromBag)
        {
            if (c.Send(new ShopDialogCloseAction()) is not SubmitStatus.Sent and var status)
                c.Log.Debug($"Ремонт: лавку не закрыл ({status})");
            _stage = Stage.Idle;
            return false;
        }
        if (c.Send(new NpcDialogCloseAction()) != SubmitStatus.Sent)
            return true;
        if (!_again)
            return GoBack(c);
        _again = false;
        (_approach, _approached, _approachFailed) = (null, null, null);
        return Next(c, Stage.Approach, "ремонт: заговорю снова");
    }

    // У NPC не вышло: «Служба недоступна» бывает временной (разговор не начался) — закрыть окно и заговорить снова через NpcRetryPause;
    // NpcTries раз не вышло: прочность ниже StopBelow или «нет денег» — фармить нельзя: стоп и Telegram; иначе — фарм и снова позже
    private bool NpcFailed(BrainContext c, string why)
    {
        if (++_tries < NpcTries)
        {
            c.Log.Warning($"Ремонт: {why} — заговорю снова через {NpcRetryPause.TotalSeconds:0} с (попытка {_tries + 1} из {NpcTries})");
            (_again, _againAt) = (true, c.Now + NpcRetryPause);
            return Next(c, Stage.Close, "ремонт: закрываю окно");
        }
        var worn = WornPercent(c.World);
        var said = c.World.Chat.Where(m => m.Number > _chatSeen && m.Channel == ServerChannel).Select(m => m.Plain).LastOrDefault() ?? "";
        // Цена ремонта не известна — «нет денег» только по ответу сервера или по нулю в кошельке
        var broke = said.IndexOf("денег", StringComparison.OrdinalIgnoreCase) >= 0 || said.IndexOf("средств", StringComparison.OrdinalIgnoreCase) >= 0
                    || c.World.Host.Money == 0;
        if (worn >= StopBelow && !broke)
        {
            var later = TimeSpan.FromTicks(Math.Min(NpcRetryLaterMax.Ticks, NpcRetryLater.Ticks << Math.Min(_laterRounds, 10)));
            c.Log.Warning($"Ремонт: {why} — {NpcTries} попытки у {repairNpc(c)?.Name} не вышли; прочность {worn:0} % — фармлю дальше, "
                          + $"снова через {later.TotalMinutes:0} мин");
            if (_laterRounds++ == 0)
                c.Alarm("repair-later", $"Ремонт у {repairNpc(c)?.Name} не выходит, прочность {worn:0} % — продолжаю фарм, повторю позже");
            (_tries, _again, _retryAt) = (0, false, c.Now + later);
            return Next(c, Stage.Close, "ремонт: закрываю окно");
        }
        c.Send(new NpcDialogCloseAction());
        var text = $"Ремонт: {why} — {NpcTries} попытки у {repairNpc(c)?.Name} не вышли, прочность {worn:0} % — "
                   + "с ломающимися вещами не фармлю; хватает ли денег, чинит ли этот NPC?";
        (_stage, _tries) = (Stage.Idle, 0);
        c.Alarm("repair", text);
        return c.RequestStop(text);
    }

    // Из сумки не вышло: бьём дальше и пробуем снова, всё реже; лавку (если открывали) закрыть
    private bool BagFailed(BrainContext c, string why, bool close)
    {
        var wait = TimeSpan.FromTicks(Math.Min(RetryMax.Ticks, Retry.Ticks << Math.Min(_failures, 10)));
        _failures++;
        _retryAt = c.Now + wait;
        c.Log.Warning($"Ремонт: {why} — попробую снова через {wait.TotalSeconds:0} с");
        if (close)
            return Next(c, Stage.Close, "ремонт: закрываю окно");
        _stage = Stage.Idle;
        return false;
    }

    private static int LastChat(WorldState w) => w.Chat.Count == 0 ? 0 : w.Chat.Max(m => m.Number);

    // Что сервер ответил в чате после начала ремонта (« — сервер: «Служба недоступна»»); ничего — пусто
    private string ServerSaid(BrainContext c)
    {
        var said = c.World.Chat.Where(m => m.Number > _chatSeen && m.Channel == ServerChannel).Select(m => m.Plain).LastOrDefault();
        return said is null ? "" : $" — сервер: «{said}»";
    }

    private bool GoBack(BrainContext c)
    {
        // Обратно — тоже всегда перелётом: центр на земле — сесть, в воздухе — взлететь к нему
        if (home(c) is not { } spot)
        {
            _stage = Stage.Idle;
            return false;
        }
        _trip = new Trip(c, spot, c.Settings.Repair.FlightHeight * 10, what: "места");
        c.Log.Info(_trip.Walking ? "Иду обратно на фарм" : "Лечу обратно на фарм");
        _stage = Stage.Back;
        return Back(c);
    }

    private bool Back(BrainContext c)
    {
        if (_trip is null)
        {
            _stage = Stage.Idle;
            return false;
        }
        Status = $"ремонт: {(_trip.Walking ? "иду" : "лечу")} на фарм, {c.World.Host.Position.HorizontalDistanceTo(_trip.To):0} м";
        switch (_trip.Step(c))
        {
            case TripStep.Going:
                return true;
            case TripStep.Arrived:
                c.Log.Info("Вернулся на фарм");
                break;
            default:
                c.Log.Warning($"Не добрался до фарма: {_trip.Failed} — остаюсь здесь");
                break;
        }
        _trip = null;
        _stage = Stage.Idle;
        return false;
    }

    // Персонаж постоял без дела секунду: иначе сервер ответит «Выполняется другая операция»
    private bool Calmed(BrainContext c)
    {
        if (c.Runner.BodyBusy(c.World) is { } busy)
        {
            _calmSince = null;
            Status = $"ремонт: жду, пока освободится ({busy})";
            return false;
        }
        _calmSince ??= c.Now;
        Status = "ремонт: жду";
        return c.Now - _calmSince >= Calm;
    }

    private bool Next(BrainContext c, Stage stage, string status)
    {
        (_stage, _stageAt, Status) = (stage, c.Now, status);
        _calmSince = null;
        return true;
    }

    // Не вышло — до следующего «Старт» не пробуем; от NPC — обратно на фарм
    private bool GiveUp(BrainContext c, string why)
    {
        Remember(c, why);
        var atNpc = _stage is Stage.ToNpc or Stage.Approach;
        _trip = null;
        if (atNpc)
            return GoBack(c);
        _stage = Stage.Idle;
        return false;
    }

    private void Remember(BrainContext c, string why)
    {
        _gaveUp = true;
        c.Log.Warning($"Ремонт: {why} — до следующего «Старт» не чиню");
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _trip?.OnOutcome(c, outcome);
        if (outcome.Action != _approach || outcome.Status == ActionStatus.Cancelled)
            return;
        _approach = null;
        _approached = outcome.Status == ActionStatus.Confirmed;
        if (_approached == false)
            _approachFailed = outcome.Details;
    }

    public void Reset()
    {
        _stage = Stage.Idle;
        _gaveUp = false;
        (_failures, _retryAt) = (0, null);
        (_tries, _again, _againAt, _laterRounds) = (0, false, null, 0);
        _trip = null;
        (_approach, _approached, _approachFailed) = (null, null, null);
        _calmSince = null;
        Status = null;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>
/// Тело перса для водителя: бежит к последней команде 5,1 м/с по горизонтали, в глубокой воде — 3 м/с на 1,4 м ниже поверхности;
/// высота — опора Местности (на пандус поднимается, с плиты выше ступеньки падает с ускорением 10 м/с²); тела не пускают — упирается
/// и стоит. Прыжок — 10 м/с вверх, в воздухе ещё один (двойной); в воздухе бежит к последней команде, «стоять» — падает отвесно;
/// счётчик прыжков — до посадки. Своя Местность: в ней бывают тела, которых нет в сетке (растяжка, Камень грёз).
/// </summary>
internal sealed class FakeBody(Land land, Position at)
{
    private const float Run = 5.1f, Swim = 3f, SwimBelow = 1.4f, SwimDepth = 1.6f;

    private DriveCommand? _command;
    private (float X, float Y, float R)? _throwBack;
    private Position? _back;
    // Скорость вверх в воздухе, м/с; null — на земле
    private float? _rise;

    public Position At { get; set; } = at;

    /// <summary>Прыжков с отрыва (0 — на земле или падает без прыжка).</summary>
    public int Jumps { get; private set; }

    /// <summary>Счётчик прыжков и скорость вверх не читаются (поле не найдено для сервера).</summary>
    public bool JumpsUnknown { get; set; }

    /// <summary>Прыжок не срабатывает (игра не берёт нажатие).</summary>
    public bool NoTakeoff { get; set; }

    /// <summary>Нажатий прыжка.</summary>
    public int Presses { get; private set; }

    /// <summary>Ниже этой высоты нырок не пускает (модель над целью: камень, палуба — рельеф её не знает); null — только дно.</summary>
    public float? DiveFloor { get; set; }

    /// <summary>Флаг «плывёт» из памяти (как на 1.4.6): в глубокой воде ниже поверхности (на мосту над ней — нет).</summary>
    public bool Swimming => Deep(At.X, At.Y) is { } surface && At.Height < surface - 0.5f;

    /// <summary>Флаг «плывёт» не читается (как на серверах, где память воды не найдена): водитель судит по файлам.</summary>
    public bool WaterUnknown { get; set; }

    public DriveHost Host => JumpsUnknown ? new(At, Swimming) : new(At, WaterUnknown ? null : Swimming, Jumps: Jumps, RiseSpeed: _rise ?? 0);

    /// <summary>Сервер откидывает назад: вошёл в круг — следующим шагом обратно, где был (клиент пускает, сервер — нет).</summary>
    public void ThrowBack(float x, float y, float r) => _throwBack = (x, y, r);

    public void Command(DriveCommand command)
    {
        if (command.Move != DriveMove.Jump)
        {
            _command = command;
            return;
        }
        Presses++;
        if (NoTakeoff || Jumps >= 2 || Swimming)
            return;
        (Jumps, _rise) = (Jumps + 1, JumpArc.Speed);
    }

    public void Advance(float dt)
    {
        if (_back is { } back)
        {
            (At, _back) = (back, null);
            return;
        }
        if (_rise is { } rise)
        {
            Fall(dt, rise);
            return;
        }
        if (_command is not { } command)
            return;
        // Нырок: «плыть» к точке ниже уровня плавания — прямо к ней с её высотой (не ниже дна)
        if (command.Move == DriveMove.Swim && Swimming && Deep(At.X, At.Y) is { } top && command.To.Height < top - SwimBelow)
        {
            var to = command.To with { Height = Math.Max(Math.Max(command.To.Height, land.GroundAt(command.To.X, command.To.Y) ?? command.To.Height),
                DiveFloor ?? float.MinValue) };
            var gap = At.DistanceTo(to);
            var k = gap < 1e-3f ? 0 : Math.Min(1, Swim * dt / gap);
            At = new Position(At.X + (to.X - At.X) * k, At.Height + (to.Height - At.Height) * k, At.Y + (to.Y - At.Y) * k);
            return;
        }
        float dx = command.To.X - At.X, dy = command.To.Y - At.Y;
        var distance = (float)Math.Sqrt(dx * dx + dy * dy);
        if (distance < 1e-3f)
            return;
        var step = Math.Min(distance, (Swimming ? Swim : Run) * dt);
        float x = At.X + dx / distance * step, y = At.Y + dy / distance * step;
        // Опора — от ног, а плывёт — от поверхности (выходит на берег); вода глубокая — плывёт, мелкая — идёт по дну
        var from = Swimming ? land.WaterSurface(At.X, At.Y) ?? At.Height : At.Height;
        if (land.Support(x, y, from) is not { } floor)
            return;
        float h;
        if (floor.Kind == FloorKind.Water)
            h = Deep(x, y) is { } surface ? surface - SwimBelow : land.GroundAt(x, y) ?? floor.Height;
        else
        {
            h = floor.Height;
            if (land.Blocked(x, y, h))
                return;
            // Пол ниже ступеньки — сошёл с края: падает
            if (h < At.Height - HostBody.StepHeight)
                (h, _rise) = (At.Height, 0);
        }
        var was = At;
        At = new Position(x, h, y);
        if (_throwBack is { } t && (x - t.X) * (x - t.X) + (y - t.Y) * (y - t.Y) < t.R * t.R)
            _back = was;
    }

    // В воздухе: по горизонтали — к команде (тело не пускает — не сдвигается), по высоте — дуга; сел на опору — на землю
    private void Fall(float dt, float rise)
    {
        float x = At.X, y = At.Y;
        if (_command is { } command)
        {
            float dx = command.To.X - x, dy = command.To.Y - y;
            var distance = (float)Math.Sqrt(dx * dx + dy * dy);
            var step = Math.Min(distance, Run * dt);
            if (distance > 1e-3f && !land.Blocked(x + dx / distance * step, y + dy / distance * step, At.Height))
                (x, y) = (x + dx / distance * step, y + dy / distance * step);
        }
        var h = At.Height + rise * dt - land.Jumps.Gravity * dt * dt / 2;
        rise -= land.Jumps.Gravity * dt;
        if (rise < 0 && land.Support(x, y, At.Height) is { } floor && h <= floor.Height)
            (h, _rise, Jumps) = (floor.Kind == FloorKind.Water && Deep(x, y) is { } surface ? surface - SwimBelow : floor.Height, null, 0);
        else
            _rise = rise;
        At = new Position(x, h, y);
    }

    private float? Deep(float x, float y)
        => land.WaterSurface(x, y) is { } s && s - (land.GroundAt(x, y) ?? s) >= SwimDepth ? s : null;
}

/// <summary>Сетка вокруг перса без ожидания: ответ готов сразу, препятствия разложены до следующего вопроса (шаги детерминированы).</summary>
internal sealed class SyncMap(NavMap nav) : IDriveMap
{
    public int StuckPlaces { get; private set; }

    /// <summary>Поисков пути и перебранных ими узлов.</summary>
    public int Searches { get; private set; }
    public int Iterations { get; private set; }
    public TimeSpan SearchTime { get; private set; }

    public Task<NavRoute> FindPath(Position from, Position to, NavCosts? costs = null)
    {
        var route = nav.FindPath(from, to, costs).Result;
        (Searches, Iterations, SearchTime) = (Searches + 1, Iterations + route.Iterations, SearchTime + route.SearchTime);
        return Task.FromResult(route);
    }

    public Task<float?> RouteCost(Position from, IReadOnlyList<NavPoint> points, NavCosts? costs = null)
        => Task.FromResult(nav.RouteCost(from, points, costs).Result);

    public Task AddStuck(Position at, float radius, TimeSpan life)
    {
        StuckPlaces++;
        nav.AddStuck(at, radius, life).Wait();
        Settle();
        return Task.CompletedTask;
    }

    public Task BanLink(Position from, Position to, TimeSpan life)
    {
        Banned.Add((from, to));
        return nav.BanLink(from, to, life);
    }

    /// <summary>Переходы, запрещённые водителем.</summary>
    public List<(Position From, Position To)> Banned { get; } = new();

    public (int Quad, bool Built)? Stored(float x, float y) => nav.Stored(x, y);

    public void Want(Position at) => nav.Want(at);

    public int Version => nav.Version;

    public void SetNpcs(IEnumerable<NavNpc> npcs)
    {
        nav.SetNpcs(npcs);
        Settle();
    }

    public void SetMobs(IEnumerable<NavMob> mobs, float margin)
    {
        nav.SetMobs(mobs, margin);
        Settle();
    }

    private void Settle() => Assert.True(nav.Settle().Wait(TimeSpan.FromSeconds(30)));
}

/// <summary>Сетка по сценарию теста: путь и цена остатка — функции от места перса.</summary>
internal sealed class ScriptMap : IDriveMap
{
    public Func<Position, NavRoute> Path { get; set; } = _ => NavRoute.Fail(NavRouteStatus.Loading, "грузится", 5);

    /// <summary>Путь от места перса к точке поиска (цель или точка участка); задан — вместо <see cref="Path"/>.</summary>
    public Func<Position, Position, NavRoute>? PathTo { get; set; }

    /// <summary>Квадрат и готовность сетки у точки (по умолчанию — квадрат 0, готов).</summary>
    public Func<float, float, (int Quad, bool Built)?> Place { get; set; } = (_, _) => (0, true);

    /// <summary>Точки поиска (куда искали путь) и подгрузки заранее.</summary>
    public List<Position> Searched { get; } = new();
    public List<Position> Wanted { get; } = new();

    /// <summary>Цена остатка старого пути; по умолчанию — длина ломаной.</summary>
    public Func<Position, IReadOnlyList<Position>, float?> Cost { get; set; } = Length;

    public int Searches { get; private set; }

    /// <summary>Цены последнего поиска.</summary>
    public NavCosts? Costs { get; private set; }

    /// <summary>Все поиски по порядку: куда и глубокий ли (предел шагов больше обычного).</summary>
    public List<(Position To, bool Deep)> Asked { get; } = new();

    public Task<NavRoute> FindPath(Position from, Position to, NavCosts? costs = null)
    {
        Searches++;
        Costs = costs;
        Searched.Add(to);
        Asked.Add((to, costs?.MaxIterations > new NavCosts().MaxIterations));
        return Task.FromResult(PathTo?.Invoke(from, to) ?? Path(from));
    }

    public Task<float?> RouteCost(Position from, IReadOnlyList<NavPoint> points, NavCosts? costs = null)
        => Task.FromResult(Cost(from, points.Select(p => p.At).ToList()));

    public Task AddStuck(Position at, float radius, TimeSpan life) => Task.CompletedTask;

    /// <summary>Переходы, запрещённые водителем, и на сколько.</summary>
    public List<(Position From, Position To, TimeSpan Life)> Banned { get; } = new();

    public Task BanLink(Position from, Position to, TimeSpan life)
    {
        Banned.Add((from, to, life));
        return Task.CompletedTask;
    }

    public (int Quad, bool Built)? Stored(float x, float y) => Place(x, y);

    public void Want(Position at) => Wanted.Add(at);

    /// <summary>Версия сетки: тест меняет, когда «сетка изменилась».</summary>
    public int Version { get; set; }

    public void SetNpcs(IEnumerable<NavNpc> npcs)
    {
    }

    public void SetMobs(IEnumerable<NavMob> mobs, float margin)
    {
    }

    public static float? Length(Position from, IReadOnlyList<Position> points)
    {
        float length = 0;
        var a = from;
        foreach (var b in points)
            (length, a) = (length + a.HorizontalDistanceTo(b), b);
        return length;
    }

    /// <summary>Путь через точки с видом отрезка (начало перехода — точка с видом перехода, следующая — его конец), цена — длина.</summary>
    public static NavRoute Route(Position from, params NavPoint[] points)
    {
        var length = Length(from, points.Select(p => p.At).ToList())!.Value;
        return new NavRoute(NavRouteStatus.Found, "", new[] { new NavPoint(from, NavArea.Ground, from.Height) }.Concat(points).ToList())
        {
            Length = length,
            Seconds = length / NavCosts.RunSpeed,
            Cost = length,
        };
    }

    /// <summary>Путь по ровному через точки (x; y), цена — длина × <paramref name="factor"/>.</summary>
    public static NavRoute Route(Position from, NavRouteStatus status, float factor, params (float X, float Y)[] points)
    {
        var all = new[] { new NavPoint(from, NavArea.Ground, from.Height) }
            .Concat(points.Select(p => new NavPoint(new Position(p.X, 0, p.Y), NavArea.Ground, 0))).ToList();
        var length = Length(from, all.Skip(1).Select(p => p.At).ToList())!.Value;
        return new NavRoute(status, status == NavRouteStatus.Found ? "" : "не посчитался", all)
        {
            Length = length,
            Seconds = length / NavCosts.RunSpeed,
            Cost = length * factor,
        };
    }
}

/// <summary>Прогон водителя шагами по 0,1 с с телом: команды — телу, строки и просьбы постройки — в списки.</summary>
internal sealed class DriveRun(GroundDrive drive, FakeBody body)
{
    public const float Dt = 0.1f;

    public List<DriveCommand> Commands { get; } = new();
    public List<string> Log { get; } = new();
    public List<int> Builds { get; } = new();

    /// <summary>Снимок водителя.</summary>
    public DriveState State => drive.State;

    /// <summary>Время с начала, с.</summary>
    public float Time { get; private set; }

    public DateTime Now => new DateTime(2026, 1, 1).AddSeconds(Time);

    /// <summary>Шаги, пока не кончится поход или не выйдет время; <paramref name="each"/> — перед шагом (опыт меняет мир).</summary>
    public DriveState Go(float seconds, Action<DriveRun>? each = null)
    {
        var until = Time + seconds;
        while (Time < until - 1e-3f && !drive.Done)
        {
            each?.Invoke(this);
            var step = drive.Tick(Now, body.Host);
            if (step.Command is { } command)
            {
                Commands.Add(command);
                body.Command(command);
            }
            Log.AddRange(step.Log);
            if (step.Build is { } quad)
                Builds.Add(quad);
            body.Advance(Dt);
            Time += Dt;
        }
        return drive.State;
    }

    public string Text => string.Join("\n", Log);
}

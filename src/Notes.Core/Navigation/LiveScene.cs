using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.World;
using Newtonsoft.Json;

namespace Notes.Core.Navigation;

/// <summary>
/// Отладка: живая 3D-картинка «как видит бот» в браузере. Маленький сервер только на этом компьютере (localhost): страница
/// (<see cref="AirScene.Page"/>) раз в 250 мс спрашивает /state — перс, мобы, куда бот идёт и умный путь туда; землю и тела —
/// /scene, когда перс ушёл далеко. Только читает снимок мира, который бот и так делает: на игру и бота не влияет.
/// Умный путь (<see cref="PathPlanner"/>) только показывается — бот по нему пока не ходит.
/// </summary>
public sealed class LiveScene : IDisposable
{
    /// <summary>Что сейчас: снимок мира, что пишет бот, куда идёт (null — никуда).</summary>
    /// <param name="Walking">Бот идёт по земле (не летит): путь по земле, иначе по воздуху.</param>
    /// <param name="Path">Путь, по которому перс идёт сейчас (ведение, этап): показать его, а не считать свой.</param>
    /// <param name="AggroMargin">Запас к агру, как у бота (настройка «Ходьба»), м: шары «с запасом» и свой путь.</param>
    public readonly record struct Now(WorldState? World, string? Status, Position? Goal, string? GoalName, bool Walking = false,
        PlannedPath? Path = null, float AggroMargin = DefaultAggroMargin);

    /// <summary>Запас к агру, если бот не запущен (как в настройках по умолчанию), м.</summary>
    public const float DefaultAggroMargin = 5f;

    // Земля и тела в /scene — квадрат с такой половиной стороны вокруг перса, м
    private const float SceneReach = 300f;
    // Дальше этого путь не считаем: чтение квадратов на десятки секунд
    private const float MaxPath = 1000f;
    private static readonly TimeSpan Replan = TimeSpan.FromMilliseconds(700);

    private readonly AirMap _map;
    private readonly Func<Now> _now;
    private readonly PathPlanner _planner;
    private readonly Travel.MobMotion _motion = new();
    private readonly HttpListener _listener = new();
    private readonly object _lock = new();
    private Task? _planning;
    private DateTime _plannedAt;
    private PlannedPath? _path;
    private string? _pathInfo;
    // Куда вёл показанный путь: цель сменилась — старый путь не показываем, пока не будет нового
    private Position? _pathGoal;

    // Цель ближе этого к цели показанного пути — та же (цель-моб ходит, место у него пересчитывается)
    private const float SameGoal = 3f;
    private bool _disposed;

    public LiveScene(AirMap map, Func<Now> now)
    {
        _map = map;
        _now = now;
        _planner = new PathPlanner(map);
        var port = FreePort();
        Url = $"http://localhost:{port}/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        new Thread(Serve) { IsBackground = true, Name = "Отладка: сцена" }.Start();
    }

    public string Url { get; }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private void Serve()
    {
        while (!_disposed)
        {
            HttpListenerContext context;
            try
            {
                context = _listener.GetContext();
            }
            catch (Exception) when (_disposed)
            {
                return;
            }
            catch (HttpListenerException)
            {
                return;
            }

            ThreadPool.QueueUserWorkItem(_ => Answer(context));
        }
    }

    private void Answer(HttpListenerContext context)
    {
        try
        {
            var path = context.Request.Url.AbsolutePath.Trim('/');
            var (body, type) = path switch
            {
                "" => (AirScene.Page, "text/html"),
                "state" => (JsonConvert.SerializeObject(State()), "application/json"),
                "scene" => (Scene(context.Request.QueryString["x"], context.Request.QueryString["y"]), "application/json"),
                _ => ((string?)null, ""),
            };
            if (body is null)
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.ContentType = type + "; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }
        catch (Exception)
        {
            // Страницу закрыли посреди ответа и т.п. — отладке не важно
            try { context.Response.Abort(); } catch (Exception) { }
        }
    }

    private AirScene.State State()
    {
        var now = _now();
        if (now.World is not { } w)
            return new AirScene.State { Status = "мир не читается (перс не в игре?)" };

        _motion.Observe(w.Time, w.Npcs);
        var state = AirScene.FromWorld(w, now.AggroMargin, _motion);
        state.Status = now.Status;
        if (Brain.WaterHere.Of(w.Host, _planner) is { Wet: true } water)
            state.Water = water.ToString();
        if (now.Goal is { } goal)
        {
            state.Goal = AirScene.Point(goal);
            state.GoalName = now.GoalName;
            if (now.Path is { } walking)
                Set(walking, $"иду: {walking}", goal);
            else
                PlanInBackground(w, goal, now.Walking && w.Host.Flying != true ? PathMode.Ground : PathMode.Air, now.AggroMargin);
            lock (_lock)
            {
                // Путь к прошлой цели (выкопали, новая цель, а нового пути ещё нет) — не показываем: мелькал старый путь
                var current = _pathGoal is { } was && was.DistanceTo(goal) <= SameGoal;
                if (current && _path is { Found: true } path)
                {
                    state.Path = AirScene.Line(path, _planner.SpaceAround(path.Points[0], path.Points[path.Points.Count - 1])).Select(AirScene.Point).ToList();
                    state.Turns = path.Mode == PathMode.Ground ? path.Points.Skip(1).Take(path.Points.Count - 2).Select(AirScene.Point).ToList() : null;
                }
                state.Info = current ? _pathInfo : "считаю путь…";
            }
        }
        return state;
    }

    // Путь считается в фоне: первый раз место читается секунды, а /state должен отвечать сразу
    private void PlanInBackground(WorldState w, Position goal, PathMode mode, float margin)
    {
        lock (_lock)
        {
            if (_planning is { IsCompleted: false } || DateTime.UtcNow - _plannedAt < Replan)
                return;
            _plannedAt = DateTime.UtcNow;
            _planning = Task.Run(() => Plan(w, goal, mode, margin));
        }
    }

    // Тот же наш путь, что поведёт бота (PathPlanner): по земле или по воздуху (с облётом агра)
    private void Plan(WorldState w, Position goal, PathMode mode, float margin)
    {
        var from = w.Host.Position;
        _planner.UseSpeeds(w.Host.RunSpeed, w.Host.FlySpeed);
        if (from.HorizontalDistanceTo(goal) > MaxPath)
        {
            Set(null, $"цель в {from.HorizontalDistanceTo(goal):0} м — дальше {MaxPath:0} м путь не считаю", goal);
            return;
        }

        try
        {
            var started = DateTime.UtcNow;
            var speed = mode == PathMode.Air ? _planner.Fly : _planner.Run;
            var path = _planner.Plan(from, goal, mode, AirDanger.FromMobs(w.Npcs, margin, _motion, from, speed), npcs: GroundPillar.FromNpcs(w.Npcs));
            var ms = (DateTime.UtcNow - started).TotalMilliseconds;
            Set(path, $"умный путь {path}, {ms:0} мс", goal);
        }
        catch (Exception e)
        {
            Set(null, "путь не посчитался: " + e.Message, goal);
        }
    }

    private void Set(PlannedPath? path, string info, Position goal)
    {
        lock (_lock)
        {
            _path = path;
            _pathInfo = info;
            _pathGoal = goal;
        }
    }

    private string Scene(string? xs, string? ys)
    {
        if (!float.TryParse(xs, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            || !float.TryParse(ys, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return "null";
        var space = _map.Space(x - SceneReach, y - SceneReach, x + SceneReach, y + SceneReach);
        return AirScene.SceneJson(space, space.Brushes, x - SceneReach, y - SceneReach, x + SceneReach, y + SceneReach);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

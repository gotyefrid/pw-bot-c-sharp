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
/// Умный путь только показывается — бот по нему не летает.
/// </summary>
public sealed class LiveScene : IDisposable
{
    /// <summary>Что сейчас: снимок мира, что пишет бот, куда идёт (null — никуда).</summary>
    /// <param name="Walking">Бот идёт по земле (не летит): путь — земной обход (<see cref="PathFinder"/>), как ходит сам бот.</param>
    public readonly record struct Now(WorldState? World, string? Status, Position? Goal, string? GoalName, bool Walking = false);

    // Земля и тела в /scene — квадрат с такой половиной стороны вокруг перса, м
    private const float SceneReach = 300f;
    // Дальше этого путь не считаем: чтение квадратов на десятки секунд
    private const float MaxPath = 1000f;
    private const float AggroMargin = 5f;
    private static readonly TimeSpan Replan = TimeSpan.FromMilliseconds(700);

    private readonly AirMap _map;
    private readonly Func<Now> _now;
    private readonly Func<Position, (IWalkArea Tight, IWalkArea Comfort)?>? _groundArea;
    private List<float[]>? _turns;
    private readonly HttpListener _listener = new();
    private readonly object _lock = new();
    private Task? _planning;
    private DateTime _plannedAt;
    private AirPathResult? _path;
    private string? _pathInfo;
    private (int, int, int, int)? _spaceKey;
    private AirSpace? _space;
    private bool _disposed;

    /// <param name="groundArea">Поле для земного обхода вокруг точки (<see cref="ObstacleMap.Around"/>); null — земной путь не показываем.</param>
    public LiveScene(AirMap map, Func<Now> now, Func<Position, (IWalkArea Tight, IWalkArea Comfort)?>? groundArea = null)
    {
        _map = map;
        _now = now;
        _groundArea = groundArea;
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

        var state = AirScene.FromWorld(w, AggroMargin);
        state.Status = now.Status;
        if (now.Goal is { } goal)
        {
            state.Goal = AirScene.Point(goal);
            state.GoalName = now.GoalName;
            PlanInBackground(w, goal, now.Walking);
            lock (_lock)
            {
                if (_path is { Found: true } path)
                {
                    state.Path = path.Points.Select(AirScene.Point).ToList();
                    state.Turns = _turns;
                }
                state.Info = _pathInfo;
            }
        }
        return state;
    }

    // Путь считается в фоне: первый раз квадраты читаются секунды, а /state должен отвечать сразу
    private void PlanInBackground(WorldState w, Position goal, bool walking)
    {
        lock (_lock)
        {
            if (_planning is { IsCompleted: false } || DateTime.UtcNow - _plannedAt < Replan)
                return;
            _plannedAt = DateTime.UtcNow;
            _planning = Task.Run(() =>
            {
                if (walking && w.Host.Flying != true)
                    PlanWalk(w, goal);
                else
                    Plan(w, goal);
            });
        }
    }

    // По земле — тот же обход, которым ходит бот (камни, дома, стволы); высота точек — земля из рельефа
    private void PlanWalk(WorldState w, Position goal)
    {
        var from = new PathPoint(w.Host.Position.X, w.Host.Position.Y);
        var to = new PathPoint(goal.X, goal.Y);
        if (from.DistanceTo(to) > PathFinder.MaxDistance)
        {
            Set(null, $"бежит к цели в {from.DistanceTo(to):0} м — земной обход дальше {PathFinder.MaxDistance:0} м не строится, бот бежит по прямой");
            return;
        }
        if (_groundArea?.Invoke(w.Host.Position) is not { } area)
        {
            Set(null, "земной обход: препятствия ещё читаются");
            return;
        }

        var started = DateTime.UtcNow;
        var path = PathFinder.FindWithMargin(area.Comfort, area.Tight, from, to);
        var ms = (DateTime.UtcNow - started).TotalMilliseconds;
        if (!path.Found)
        {
            Set(null, $"по земле пути нет: {path.Problem}");
            return;
        }

        // Отрезки — через 2 м по земле, чтобы линия шла по рельефу, а не сквозь холм
        var points = new List<Position>();
        var turns = new List<float[]>();
        for (var i = 0; i < path.Points.Count; i++)
        {
            var b = path.Points[i];
            if (i > 0)
            {
                var a = path.Points[i - 1];
                var steps = Math.Max(1, (int)(a.DistanceTo(b) / 2));
                for (var k = 1; k < steps; k++)
                    points.Add(OnGround(a.X + (b.X - a.X) * k / steps, a.Y + (b.Y - a.Y) * k / steps, w.Host.Position.Height));
            }
            var p = i == 0 ? w.Host.Position : i == path.Points.Count - 1 ? goal : OnGround(b.X, b.Y, w.Host.Position.Height);
            points.Add(p);
            if (i > 0 && i < path.Points.Count - 1)
                turns.Add(AirScene.Point(p));
        }

        var result = new AirPathResult(points, null, path.Explored);
        lock (_lock)
        {
            _path = result;
            _turns = turns;
            _pathInfo = string.Format(CultureInfo.CurrentCulture, "по земле {0:0} м (прямо {1:0} м), отрезков {2}{3}, {4:0} мс",
                path.Length, from.DistanceTo(to), path.Points.Count - 1, path.Tight ? ", впритирку" : "", ms);
        }
    }

    private Position OnGround(float x, float y, float fallback) => new(x, (_map.Terrain.GroundAt(x, y) ?? fallback) + 0.3f, y);

    private void Plan(WorldState w, Position goal)
    {
        var from = w.Host.Position;
        var flat = Math.Sqrt((goal.X - from.X) * (goal.X - from.X) + (goal.Y - from.Y) * (goal.Y - from.Y));
        if (flat > MaxPath)
        {
            Set(null, $"цель в {flat:0} м — дальше {MaxPath:0} м путь не считаю");
            return;
        }

        try
        {
            var space = SpaceAround(from, goal);
            var started = DateTime.UtcNow;
            var finder = new AirPathFinder(space, new AirPathOptions { Dangers = AirDanger.FromMobs(w.Npcs, AggroMargin) });
            var path = finder.Find(from, goal);
            var ms = (DateTime.UtcNow - started).TotalMilliseconds;
            Set(path, path.Found
                ? string.Format(CultureInfo.CurrentCulture, "умный путь {0:0} м (прямо {1:0} м), отрезков {2}, набор высоты {3:0} м, {4:0} мс",
                    path.Length, AirPathResult.Distance(from, goal), path.Points.Count - 1, path.Climb, ms)
                : $"умного пути нет: {path.Problem}");
        }
        catch (Exception e)
        {
            Set(null, "путь не посчитался: " + e.Message);
        }
    }

    private void Set(AirPathResult? path, string info)
    {
        lock (_lock)
        {
            _path = path;
            _turns = null;
            _pathInfo = info;
        }
    }

    // Воздух — квадратом по 200 м с запасом вокруг перса и цели; тот же квадрат — тот же воздух, не пересобираем
    private AirSpace SpaceAround(Position a, Position b)
    {
        const float grid = 200f;
        var margin = Math.Max(60f, Math.Min(400f, AirPathResult.Distance(a, b) * 0.4f)) + 20;
        var key = ((int)Math.Floor((Math.Min(a.X, b.X) - margin) / grid), (int)Math.Floor((Math.Min(a.Y, b.Y) - margin) / grid),
            (int)Math.Ceiling((Math.Max(a.X, b.X) + margin) / grid), (int)Math.Ceiling((Math.Max(a.Y, b.Y) + margin) / grid));
        lock (_lock)
            if (_spaceKey == key && _space is not null)
                return _space;
        var space = _map.Space(key.Item1 * grid, key.Item2 * grid, key.Item3 * grid, key.Item4 * grid);
        lock (_lock)
        {
            _spaceKey = key;
            _space = space;
        }
        return space;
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

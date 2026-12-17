using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Отладка: живая 3D-картинка «как видит бот» в браузере — на данных нового пути. Маленький сервер только на этом компьютере
/// (localhost). Страница раз в 250 мс спрашивает /state — перс, мобы, NPC, вещи, куда идёт водитель и его путь со следующей
/// точкой (переход — дугой, на переходе ли водитель); раз в секунду /mesh — сетка и препятствия (<see cref="NavMap.Picture"/>),
/// переходы и связались ли они (<see cref="NavMap.Links"/>) вокруг перса и готовые части квадратов
/// склада; землю, воду и тела (файлы карты) — /scene, когда перс ушёл далеко. Только читает: на игру и бота не влияет.
/// Оси сцены: x — восток, y — высота, z = −y мира (север — от зрителя).
/// </summary>
public sealed class LiveNav : IDisposable
{
    /// <summary>Что сейчас: снимок мира, что пишет бот, снимок водителя (null — бот не запущен).</summary>
    public readonly record struct Now(WorldState? World, string? Status, DriveState? Drive);

    // Земля и тела в /scene — квадрат с такой половиной стороны вокруг перса, м
    private const float SceneReach = 300f;
    // Сетка и препятствия в /mesh — квадрат с такой половиной стороны: многоугольников много, шлются раз в секунду, м
    private const float MeshReach = 80f;
    // Сетка не ответила за столько (грузит квадрат) — в этот раз без неё
    private static readonly TimeSpan PictureWait = TimeSpan.FromSeconds(2);

    private readonly Func<(IMapGeometry Map, NavMap Nav)?> _place;
    private readonly Func<Now> _now;
    private readonly HttpListener _listener = new();
    private volatile bool _disposed;

    /// <param name="map">Файлы карты: рельеф, вода, тела.</param>
    /// <param name="nav">Сетка подключения: многоугольники, препятствия, готовность частей в складе.</param>
    public LiveNav(IMapGeometry map, NavMap nav, Func<Now> now) : this(() => (map, nav), now)
    {
    }

    /// <param name="place">Файлы и сетка карты, где перс сейчас (спрашивается на каждый запрос: перс ушёл в подземелье — картинка за
    /// ним); null — карты места нет.</param>
    public LiveNav(Func<(IMapGeometry Map, NavMap Nav)?> place, Func<Now> now)
    {
        (_place, _now) = (place, now);
        Url = $"http://localhost:{FreePort()}/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        new Thread(Serve) { IsBackground = true, Name = "Отладка: сцена" }.Start();
    }

    public string Url { get; }

    /// <summary>Подвижное: перс и что вокруг, куда идёт водитель.</summary>
    public sealed class State
    {
        [JsonProperty("host")] public float[]? Host { get; set; }
        /// <summary>Папка карты («world», «a08»): сменилась — страница перечитывает землю и тела.</summary>
        [JsonProperty("map")] public string? Map { get; set; }
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("flying")] public bool Flying { get; set; }
        /// <summary>Перс в воде по файлам карты («в воде на 0,4 м»); нет — null.</summary>
        [JsonProperty("water")] public string? Water { get; set; }
        [JsonProperty("status")] public string? Status { get; set; }
        /// <summary>Подпись водителя: что делает, к чему, точка пути, почему; бот не запущен или походов не было — null.</summary>
        [JsonProperty("drive")] public string? Drive { get; set; }
        [JsonProperty("mobs")] public List<Mob> Mobs { get; set; } = [];
        [JsonProperty("npcs")] public List<Thing> Npcs { get; set; } = [];
        [JsonProperty("items")] public List<Thing> Items { get; set; } = [];
        [JsonProperty("pet")] public float[]? Pet { get; set; }
        [JsonProperty("goal")] public float[]? Goal { get; set; }
        [JsonProperty("goalName")] public string? GoalName { get; set; }
        /// <summary>Путь водителя: x, h, y и вид пола отрезка от точки; поход кончен — null.</summary>
        [JsonProperty("path")] public List<float[]>? Path { get; set; }
        /// <summary>Отрезки-переходы пути: номер точки начала, затем x, h, y линии до места приземления (<see cref="NavScene.Arc"/>).</summary>
        [JsonProperty("arcs")] public List<float[]>? Arcs { get; set; }
        /// <summary>Номер следующей точки пути (поворот, к которому бежит перс).</summary>
        [JsonProperty("next")] public int Next { get; set; }
        /// <summary>Водитель на переходе от следующей точки: «прыжок», «двойной прыжок», «прыжок по склону», «спуск»; нет — null.</summary>
        [JsonProperty("link")] public string? Link { get; set; }
        [JsonProperty("time")] public string? Time { get; set; }
    }

    public sealed class Mob
    {
        [JsonProperty("p")] public float[] P { get; set; } = [];
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("aggr")] public bool Aggressive { get; set; }
        [JsonProperty("r")] public int AggroRadius { get; set; }
        [JsonProperty("us")] public bool AttacksUs { get; set; }
        [JsonProperty("target")] public bool Target { get; set; }
    }

    /// <summary>NPC или вещь на земле (<see cref="Resource"/> — ресурс).</summary>
    public sealed class Thing
    {
        [JsonProperty("p")] public float[] P { get; set; } = [];
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("res")] public bool Resource { get; set; }
    }

    /// <summary>Подвижное из снимка мира и водителя.</summary>
    /// <param name="map">Вода — по файлам карты; null — не смотреть.</param>
    public static State StateOf(Now now, IMapGeometry? map = null)
    {
        if (now.World is not { } w)
            return new State { Status = "мир не читается (перс не в игре?)", Drive = now.Drive is { } d ? Caption(d) : null };

        var host = w.Host.Position;
        var state = new State
        {
            Host = Point(host),
            Name = w.Host.Name,
            Map = w.MapFolder,
            Flying = w.Host.Flying == true,
            Status = now.Status,
            Time = w.Time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        };
        if (!state.Flying && map?.WaterSurfaceAt(host.X, host.Y) is { } surface && surface - host.Height >= Land.WetDepth)
            state.Water = $"в воде на {surface - host.Height:0.0} м";
        foreach (var n in w.Npcs.Where(n => !n.IsDead))
        {
            if (n.Kind == NpcKind.Mob)
                state.Mobs.Add(new Mob
                {
                    P = Point(n.Position), Name = n.Name, Aggressive = n.Aggressive == true, AggroRadius = n.AggroRadius,
                    AttacksUs = w.AttacksUs(n), Target = n.Wid == w.Host.TargetWid,
                });
            else if (n.Kind == NpcKind.Npc)
                state.Npcs.Add(new Thing { P = Point(n.Position), Name = n.Name });
        }
        if (w.Pet is { IsSummoned: true } pet && w.Npcs.FirstOrDefault(n => n.Wid == pet.ActiveWid) is { } p)
            state.Pet = Point(p.Position);
        foreach (var i in w.GroundItems)
            state.Items.Add(new Thing { P = Point(i.Position), Name = i.Name, Resource = i.Kind != GroundItemKind.Item });

        if (now.Drive is { } drive)
        {
            state.Drive = Caption(drive);
            if (!drive.Done && drive.Trip > 0)
            {
                state.Goal = Point(drive.Goal);
                state.GoalName = drive.What;
                state.Path = drive.Points.Count > 1 ? drive.Points.Select(x => new[] { Round(x.At.X), Round(x.At.Height), Round(x.At.Y), (float)x.Area }).ToList() : null;
                state.Arcs = state.Path is null ? null : NavScene.PathArcs(drive.Points, (map as MapFiles)?.Jumps).Select(a => a.Select(Round).ToArray()).ToList();
                state.Next = drive.Next;
                // На переходе следующая точка — его начало (водитель продвигает её, когда сел)
                if (drive.Status == DriveStatus.Link && drive.Next < drive.Points.Count && NavLink.KindOf(drive.Points[drive.Next].Area) is { } kind)
                    state.Link = kind switch
                    {
                        NavLinkKind.Descent => "спуск",
                        NavLinkKind.Jump2 => "двойной прыжок",
                        NavLinkKind.SlopeJump => "прыжок по склону",
                        NavLinkKind.DescentJump => "спуск прыжком",
                        _ => "прыжок",
                    };
            }
        }
        return state;
    }

    /// <summary>Подпись водителя: «иду по пути к «Банкир», точка 3 из 7»; походов не было — null.</summary>
    public static string? Caption(DriveState d)
    {
        if (d.Trip == 0)
            return null;
        var text = new StringBuilder(d.Status switch
        {
            DriveStatus.Walking => "иду по пути",
            DriveStatus.Direct => "иду напрямик",
            DriveStatus.Waiting => "жду сетку",
            DriveStatus.Link => "переход",
            DriveStatus.Arrived => "дошёл",
            DriveStatus.Failed => "не дойти",
            _ => "остановлен",
        });
        if (d.What.Length > 0)
            text.Append($" к «{d.What}»");
        if (!d.Done && d.Points.Count > 1)
            text.Append($", точка {d.Next} из {d.Points.Count - 1}");
        if (d.Stuck > 0)
            text.Append($", застреваний {d.Stuck}");
        if (d.Reason.Length > 0)
            text.Append(" — ").Append(d.Reason);
        return text.ToString();
    }

    /// <summary>Неподвижное вокруг точки: рельеф, вода, тела (JSON-объект).</summary>
    public static string SceneJson(IMapGeometry map, float x, float y)
    {
        var json = new StringBuilder("{");
        NavScene.AppendPlace(json, map, x - SceneReach, y - SceneReach, x + SceneReach, y + SceneReach);
        return json.Append('}').ToString();
    }

    /// <summary>
    /// Сетка вокруг точки (JSON-объект): многоугольники, препятствия и переходы, части квадратов в квадрате <see cref="SceneReach"/>
    /// (x0, y0, x1, y1, 1 — готова в складе), подпись — сколько частей квадрата под точкой готово.
    /// </summary>
    /// <param name="stored">Квадрат у точки и готова ли там часть (<see cref="NavMap.Stored"/>); null — за краем карты.</param>
    public static string MeshJson(NavGrid grid, Func<float, float, (int Quad, bool Built)?> stored, float x, float y,
        IEnumerable<NavPolygon> polygons, IEnumerable<NavObstacleShape> obstacles, IEnumerable<NavLinkState>? links = null)
    {
        var json = new StringBuilder("{");
        NavScene.AppendMesh(json, polygons, obstacles, links);
        json.Append(",\"parts\":[");
        var size = grid.Settings.PartSize;
        var first = true;
        // Части ровно делят квадраты, квадраты — от угла карты: сетка частей идёт от него же
        for (var y0 = Snap(y - SceneReach, grid.OriginY); y0 < y + SceneReach; y0 += size)
            for (var x0 = Snap(x - SceneReach, grid.OriginX); x0 < x + SceneReach; x0 += size)
                if (stored(x0 + size / 2, y0 + size / 2) is { } part)
                {
                    json.Append(first ? "" : ",").Append($"[{NavScene.F(x0)},{NavScene.F(y0)},{NavScene.F(x0 + size)},{NavScene.F(y0 + size)},{(part.Built ? 1 : 0)}]");
                    first = false;
                }
        json.Append("],\"info\":\"");
        if (grid.QuadAt(x, y) is { } quad)
        {
            var built = Enumerable.Range(0, grid.PartCount).Count(p =>
            {
                var (minX, minY, maxX, maxY) = grid.PartBounds(quad, p);
                return stored((minX + maxX) / 2, (minY + maxY) / 2) is { Built: true };
            });
            json.Append($"квадрат {quad}: сетка готова {built} из {grid.PartCount} частей");
        }
        return json.Append("\"}").ToString();

        float Snap(float v, float origin) => origin + (float)Math.Floor((v - origin) / size) * size;
    }

    private static float[] Point(Position p) => [Round(p.X), Round(p.Height), Round(p.Y)];

    private static float Round(float v) => (float)Math.Round(v, 2);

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
            var query = context.Request.QueryString;
            var at = float.TryParse(query["x"], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                     && float.TryParse(query["y"], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                ? (x, y)
                : ((float X, float Y)?)null;
            var place = _place();
            var (body, type) = context.Request.Url.AbsolutePath.Trim('/') switch
            {
                "" => (Html, "text/html"),
                "state" => (JsonConvert.SerializeObject(StateOf(_now(), place?.Map)), "application/json"),
                "scene" when at is { } p && place is { } here => (SceneJson(here.Map, p.X, p.Y), "application/json"),
                "mesh" when at is { } p && place is { } here => (Mesh(here.Nav, p.X, p.Y), "application/json"),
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

    private static string Mesh(NavMap nav, float x, float y)
    {
        // Бот стоит — сетку у перса никто не спрашивает: держать место в памяти, чтобы было что показать
        nav.Want(new Position(x, 0, y));
        var picture = nav.Picture(x - MeshReach, y - MeshReach, x + MeshReach, y + MeshReach);
        var links = nav.Links(x - MeshReach, y - MeshReach, x + MeshReach, y + MeshReach);
        var (polygons, obstacles) = picture.Wait(PictureWait) ? picture.Result : (new List<NavPolygon>(), new List<NavObstacleShape>());
        return MeshJson(nav.Grid, nav.Stored, x, y, polygons, obstacles, links.Wait(PictureWait) ? links.Result : []);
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

    private const string Html = """
<!doctype html>
<html lang="ru"><head><meta charset="utf-8"><title>Как видит бот</title>
<style>
 html,body{margin:0;height:100%;background:#1b1f24;color:#dde;font:13px system-ui,sans-serif;overflow:hidden}
 #info{position:absolute;left:12px;top:10px;background:#000b;padding:8px 10px;border-radius:6px;max-width:72ch;line-height:1.5}
 #info label{cursor:pointer;user-select:none}
 .k{display:inline-block;width:10px;height:10px;border-radius:2px;margin-right:4px;vertical-align:-1px}
 #tip{position:absolute;pointer-events:none;background:#000c;padding:3px 6px;border-radius:4px;display:none}
</style>
<script type="importmap">{"imports":{"three":"https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js","three/addons/":"https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/"}}</script>
</head><body><div id="info"><b id="head">загрузка…</b><br><span id="status"></span><br><span id="drive"></span><br><span id="mesh-info"></span><br>
<span class="k" style="background:#3ddc84"></span>перс <span class="k" style="background:#ff5252"></span>куда
<span class="k" style="background:#ffffff"></span>путь водителя <span class="k" style="background:#ffd54f"></span>следующая точка
<span class="k" style="background:#c77dff"></span>тела <span class="k" style="background:#2e7d32"></span>деревья <span class="k" style="background:#2196f3"></span>вода<br>
сетка: <span class="k" style="background:#4caf50"></span>земля <span class="k" style="background:#2196f3"></span>вода <span class="k" style="background:#ffb300"></span>у стен
<span class="k" style="background:#e53935"></span>агр (как обходит водитель) <span class="k" style="background:#f06292"></span>запрет (NPC, застревание)<br>
переходы: <span class="k" style="background:#18ffff"></span>спуск <span class="k" style="background:#e040fb"></span>прыжок <span class="k" style="background:#7c4dff"></span>двойной
<span class="k" style="background:#eeff41"></span>по склону <span class="k" style="background:#9e9e9e"></span>не связался<br>
<span class="k" style="background:#ff7043"></span>агрессивный (шар — его агр) <span class="k" style="background:#90caf9"></span>мирный
<span class="k" style="background:#e53935"></span>бьёт нас <span class="k" style="background:#4dd0e1"></span>пет <span class="k" style="background:#a1887f"></span>ресурс
<span class="k" style="background:#f06292"></span>NPC<br>
части квадратов: <span class="k" style="background:#66bb6a"></span>сетка готова <span class="k" style="background:#ef5350"></span>не построена<br>
<label><input type="checkbox" id="follow" checked> следить за персом</label> &nbsp;
<label><input type="checkbox" id="mesh" checked> сетка</label> &nbsp;
<label><input type="checkbox" id="links" checked> переходы</label> &nbsp;
<label><input type="checkbox" id="bodies" checked> тела</label> &nbsp;
<label><input type="checkbox" id="water" checked> вода</label> &nbsp;
<label><input type="checkbox" id="parts" checked> части</label> &nbsp;
<label><input type="checkbox" id="spheres" checked> шары агра</label> &nbsp;
<label><input type="checkbox" id="margin" checked> агр сетки</label><br>
<small>Мышь: левая — крутить, правая — сдвиг, колесо — ближе. Север — от вас.</small></div><div id="tip"></div>
<script type="module">
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { ConvexGeometry } from 'three/addons/geometries/ConvexGeometry.js';
const PERIOD = 250, MESH_PERIOD = 1000;
const V = (x, h, y) => new THREE.Vector3(x, h, -y);
const VP = p => V(p[0], p[1], p[2]);
const $ = id => document.getElementById(id);
const AREA = { 1: 0x4caf50, 2: 0x2196f3, 3: 0xffb300, 4: 0xe53935, 5: 0x18ffff, 6: 0xe040fb, 7: 0x7c4dff, 8: 0xeeff41, 9: 0xff9100 };
const UNLINKED = 0x9e9e9e;
const points = (a, from, lift) => { const v = []; for (let k = from; k + 2 < a.length; k += 3) v.push([a[k], a[k + 1] + lift, a[k + 2]]); return v; };

const scene = new THREE.Scene();
scene.background = new THREE.Color(0x1b1f24);
const camera = new THREE.PerspectiveCamera(55, innerWidth / innerHeight, 0.3, 20000);
const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setSize(innerWidth, innerHeight); renderer.setPixelRatio(devicePixelRatio);
document.body.appendChild(renderer.domElement);
scene.add(new THREE.HemisphereLight(0xffffff, 0x334455, 1.6));
const sun = new THREE.DirectionalLight(0xffffff, 1.2); sun.position.set(300, 500, 200); scene.add(sun);
const controls = new OrbitControls(camera, renderer.domElement);
addEventListener('resize', () => { camera.aspect = innerWidth / innerHeight; camera.updateProjectionMatrix(); renderer.setSize(innerWidth, innerHeight); });
function drop(g) { if (g) { scene.remove(g); g.traverse(o => { o.geometry && o.geometry.dispose(); o.material && o.material.dispose && o.material.dispose(); }); } }

// ── Неподвижное: рельеф, вода, тела (/scene) ──
let world = null, placeGroup = null, bodiesGroup = null, waterGroup = null, loading = false;
function groundAt(x, y) {
  if (!world) return null;
  const i = Math.round((x - world.minX) / world.step), j = Math.round((y - world.minY) / world.step);
  if (i < 0 || j < 0 || i >= world.nx || j >= world.ny) return null;
  return world.ground[j * world.nx + i];
}
function grid(w, values, material, colorOf) {
  const geo = new THREE.BufferGeometry(), pos = [], col = [], idx = [];
  for (let j = 0; j < w.ny; j++) for (let i = 0; i < w.nx; i++) {
    const v = values[j * w.nx + i];
    const p = V(w.minX + i * w.step, v ?? -1e4, w.minY + j * w.step); pos.push(p.x, p.y, p.z);
    if (colorOf) { const c = colorOf(v); col.push(c.r, c.g, c.b); }
  }
  for (let j = 0; j < w.ny - 1; j++) for (let i = 0; i < w.nx - 1; i++) {
    const a = j * w.nx + i, b = a + 1, c = a + w.nx, d = c + 1;
    if ([a, b, c, d].some(k => values[k] === null)) continue;
    idx.push(a, c, b, b, c, d);
  }
  geo.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
  if (colorOf) geo.setAttribute('color', new THREE.Float32BufferAttribute(col, 3));
  geo.setIndex(idx); geo.computeVertexNormals();
  return new THREE.Mesh(geo, material);
}
function buildPlace(w) {
  drop(placeGroup);
  world = w; placeGroup = new THREE.Group(); bodiesGroup = new THREE.Group(); waterGroup = new THREE.Group();
  let lo = Infinity, hi = -Infinity;
  for (const g of w.ground) if (g !== null) { lo = Math.min(lo, g); hi = Math.max(hi, g); }
  placeGroup.add(grid(w, w.ground, new THREE.MeshLambertMaterial({ vertexColors: true, side: THREE.DoubleSide }),
    g => new THREE.Color().setHSL(0.33 - 0.25 * ((g ?? lo) - lo) / Math.max(1, hi - lo), 0.45, 0.22 + 0.45 * ((g ?? lo) - lo) / Math.max(1, hi - lo))));
  waterGroup.add(grid(w, w.water, new THREE.MeshLambertMaterial({ color: 0x2196f3, transparent: true, opacity: 0.4, side: THREE.DoubleSide, depthWrite: false })));
  const mats = [new THREE.MeshLambertMaterial({ color: 0xc77dff, transparent: true, opacity: 0.6 }), new THREE.MeshLambertMaterial({ color: 0x2e7d32, transparent: true, opacity: 0.45 })];
  for (const b of w.bodies) {
    const pts = []; for (let k = 1; k < b.length; k += 3) pts.push(V(b[k], b[k + 1], b[k + 2]));
    try { bodiesGroup.add(new THREE.Mesh(new ConvexGeometry(pts), mats[b[0]])); } catch (e) { }
  }
  bodiesGroup.visible = $('bodies').checked; waterGroup.visible = $('water').checked;
  placeGroup.add(bodiesGroup, waterGroup);
  scene.add(placeGroup);
  if (lastMesh) buildMesh(lastMesh);
}
$('bodies').onchange = () => { if (bodiesGroup) bodiesGroup.visible = $('bodies').checked; };
$('water').onchange = () => { if (waterGroup) waterGroup.visible = $('water').checked; };

// ── Сетка водителя, препятствия, части квадратов (/mesh) ──
let meshGroup = null, lastMesh = null, meshLoading = false, meshAt = 0;
function buildMesh(m) {
  drop(meshGroup); lastMesh = m; meshGroup = new THREE.Group();
  $('mesh-info').textContent = m.info || '';
  const polys = new THREE.Group(), byArea = {}, edges = [];
  for (const p of m.polys) {
    const a = p[0], v = []; for (let k = 1; k < p.length; k += 3) v.push(V(p[k], p[k + 1] + 0.05, p[k + 2]));
    const t = byArea[a] ??= [];
    for (let k = 1; k + 1 < v.length; k++) t.push(v[0], v[k], v[k + 1]);
    for (let k = 0; k < v.length; k++) edges.push(v[k], v[(k + 1) % v.length]);
  }
  for (const a in byArea)
    polys.add(new THREE.Mesh(new THREE.BufferGeometry().setFromPoints(byArea[a]), new THREE.MeshBasicMaterial({ color: AREA[a] ?? 0x999999, transparent: true, opacity: 0.4, side: THREE.DoubleSide, depthWrite: false })));
  polys.add(new THREE.LineSegments(new THREE.BufferGeometry().setFromPoints(edges), new THREE.LineBasicMaterial({ color: 0x000000, transparent: true, opacity: 0.3 })));
  polys.visible = $('mesh').checked; polys.name = 'mesh';
  meshGroup.add(polys);
  // Препятствия — цилиндры или коробки по осям (NPC) от низа; агр — прозрачный, запрет — плотнее
  const aggro = new THREE.Group(); aggro.name = 'aggro'; aggro.visible = $('margin').checked; meshGroup.add(aggro);
  for (const [x, h, y, r, tall, area, box] of m.obstacles) {
    const o = new THREE.Mesh(box ? new THREE.BoxGeometry(2 * r, tall, 2 * r) : new THREE.CylinderGeometry(r, r, tall, 24, 1, area !== 0),
      new THREE.MeshLambertMaterial({ color: area === 4 ? 0xe53935 : 0xf06292, transparent: true, opacity: area === 4 ? 0.12 : 0.5, side: THREE.DoubleSide, depthWrite: false }));
    o.position.copy(V(x, h + tall / 2, y)); (area === 4 ? aggro : meshGroup).add(o);
  }
  // Переходы — линией цветом вида; начало или конец не связался (поиску не виден) — серой
  const links = new THREE.Group(); links.name = 'links'; links.visible = $('links').checked; meshGroup.add(links);
  for (const l of m.links)
    links.add(new THREE.Line(new THREE.BufferGeometry().setFromPoints(points(l, 3, 0.15).map(VP)),
      new THREE.LineBasicMaterial({ color: l[1] && l[2] ? AREA[l[0]] : UNLINKED, transparent: true, opacity: 0.7 })));
  // Части квадратов — рамка по земле (если она загружена), иначе на высоте перса
  const parts = new THREE.Group(); parts.name = 'parts'; parts.visible = $('parts').checked; meshGroup.add(parts);
  const level = lastHost ? lastHost.y : 0;
  for (const [x0, y0, x1, y1, built] of m.parts) {
    const pts = [], n = 64, at = (x, y) => V(x, (groundAt(x, y) ?? level) + 0.6, y);
    for (let k = 0; k <= n; k++) pts.push(at(x0 + (x1 - x0) * k / n, y0));
    for (let k = 0; k <= n; k++) pts.push(at(x1, y0 + (y1 - y0) * k / n));
    for (let k = 0; k <= n; k++) pts.push(at(x1 - (x1 - x0) * k / n, y1));
    for (let k = 0; k <= n; k++) pts.push(at(x0, y1 - (y1 - y0) * k / n));
    parts.add(new THREE.Line(new THREE.BufferGeometry().setFromPoints(pts), new THREE.LineBasicMaterial({ color: built ? 0x66bb6a : 0xef5350 })));
  }
  scene.add(meshGroup);
}
for (const id of ['mesh', 'margin', 'parts', 'links'])
  $(id).onchange = () => { const g = meshGroup && meshGroup.getObjectByName(id === 'margin' ? 'aggro' : id); if (g) g.visible = $(id).checked; };

// ── Подвижное (/state): пересобирается на каждый ответ ──
let dyn = null, firstView = true, lastHost = null;
const tipItems = [];
function ball(g, p, r, c) {
  const m = new THREE.Mesh(new THREE.SphereGeometry(r, 16, 12), new THREE.MeshLambertMaterial({ color: c }));
  m.position.copy(VP(p)); g.add(m); return m;
}
function line(g, pts, c, dashed) {
  const geo = new THREE.BufferGeometry().setFromPoints(pts.map(VP));
  const l = new THREE.Line(geo, dashed ? new THREE.LineDashedMaterial({ color: c, dashSize: 3, gapSize: 2 }) : new THREE.LineBasicMaterial({ color: c }));
  if (dashed) l.computeLineDistances(); g.add(l);
}
function drawState(s) {
  drop(dyn); dyn = new THREE.Group(); tipItems.length = 0;
  $('head').textContent = (s.name || '') + (s.time ? ' · ' + s.time : '') + (s.flying ? ' · в полёте' : s.water ? ' · ' + s.water : ' · на земле');
  $('status').textContent = s.status || '';
  $('drive').textContent = s.drive ? 'Водитель: ' + s.drive : '';
  if (s.host) {
    tipItems.push([ball(dyn, s.host, 1.4, 0x3ddc84), s.name || 'перс']);
    const g = groundAt(s.host[0], s.host[2]); if (g !== null && s.host[1] - g > 1) line(dyn, [s.host, [s.host[0], g, s.host[2]]], 0x3ddc84, true);
  }
  if (s.pet) tipItems.push([ball(dyn, s.pet, 0.9, 0x4dd0e1), 'пет']);
  for (const it of s.items) {
    const m = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshLambertMaterial({ color: it.res ? 0xa1887f : 0xfff59d }));
    m.position.copy(VP(it.p)).add(new THREE.Vector3(0, 0.5, 0)); dyn.add(m); tipItems.push([m, it.name]);
  }
  for (const n of s.npcs) {
    const m = new THREE.Mesh(new THREE.CylinderGeometry(0.4, 0.4, 2.2, 12), new THREE.MeshLambertMaterial({ color: 0xf06292 }));
    m.position.copy(VP(n.p)).add(new THREE.Vector3(0, 1.1, 0)); dyn.add(m); tipItems.push([m, 'NPC: ' + (n.name || '')]);
  }
  for (const m of s.mobs) {
    const cone = new THREE.Mesh(new THREE.ConeGeometry(0.9, 2.6, 8), new THREE.MeshLambertMaterial({ color: m.us ? 0xe53935 : m.aggr ? 0xff7043 : 0x90caf9 }));
    cone.position.copy(VP(m.p)).add(new THREE.Vector3(0, 1.3, 0)); dyn.add(cone);
    tipItems.push([cone, m.name + (m.aggr ? ` (агр ${m.r} м)` : '') + (m.us ? ' — бьёт нас' : '') + (m.target ? ' — цель' : '')]);
    if (m.target) { const r = new THREE.Mesh(new THREE.TorusGeometry(1.6, 0.15, 6, 24), new THREE.MeshBasicMaterial({ color: 0xffffff })); r.rotation.x = Math.PI / 2; r.position.copy(VP(m.p)).add(new THREE.Vector3(0, 0.2, 0)); dyn.add(r); }
    if ($('spheres').checked && m.aggr && m.r > 0) {
      const sphere = new THREE.Mesh(new THREE.SphereGeometry(m.r, 24, 16), new THREE.MeshLambertMaterial({ color: 0xff7043, transparent: true, opacity: 0.14, depthWrite: false }));
      sphere.position.copy(VP(m.p)); dyn.add(sphere);
    }
  }
  if (s.goal) {
    tipItems.push([ball(dyn, s.goal, 1.2, 0xff5252), 'куда: ' + (s.goalName || '')]);
    if (s.host) line(dyn, [s.host, s.goal], 0x888888, true);
  }
  // Путь водителя: пройденное — тусклое, впереди — цветом пола отрезка, переход — его дугой; следующая точка — жёлтый шар, к ней
  // от перса — линия
  if (s.path) {
    const up = p => [p[0], p[1] + 0.3, p[2]];
    const arcs = {}; for (const a of s.arcs || []) arcs[a[0]] = points(a, 1, 0.3);
    for (let i = 1; i < s.path.length; i++) {
      const a = s.path[i - 1], ahead = i >= s.next, c = a[3] === 1 ? 0xffffff : AREA[a[3]] ?? 0xffffff;
      const l = new THREE.Line(new THREE.BufferGeometry().setFromPoints((arcs[i - 1] ?? [up(a), up(s.path[i])]).map(VP)),
        new THREE.LineBasicMaterial({ color: c, transparent: !ahead, opacity: ahead ? 1 : 0.3 }));
      dyn.add(l);
    }
    s.path.forEach((p, i) => { if (i !== s.next) tipItems.push([ball(dyn, up(p), 0.35, i < s.next ? 0x777777 : 0xffffff), 'точка ' + i]); });
    const next = s.path[s.next];
    if (next) {
      tipItems.push([ball(dyn, up(next), 0.8, 0xffd54f), 'следующая точка ' + s.next]);
      if (s.host) line(dyn, [s.host, up(next)], 0xffd54f, false);
    }
  }
  scene.add(dyn);

  if (s.host) {
    const hv = VP(s.host);
    if (firstView) {
      camera.position.copy(hv).add(new THREE.Vector3(-40, 60, 90)); controls.target.copy(hv); firstView = false;
    } else if ($('follow').checked && lastHost) {
      const d = hv.clone().sub(lastHost); camera.position.add(d); controls.target.add(d);
    }
    lastHost = hv;
  }
}

// Подсказка при наведении
const ray = new THREE.Raycaster(), mouse = new THREE.Vector2();
renderer.domElement.addEventListener('mousemove', e => {
  mouse.set(e.clientX / innerWidth * 2 - 1, -e.clientY / innerHeight * 2 + 1); ray.setFromCamera(mouse, camera);
  const hit = ray.intersectObjects(tipItems.map(t => t[0]))[0], tip = $('tip');
  if (!hit) { tip.style.display = 'none'; return; }
  tip.textContent = tipItems.find(t => t[0] === hit.object)[1]; tip.style.display = 'block';
  tip.style.left = e.clientX + 12 + 'px'; tip.style.top = e.clientY + 12 + 'px';
});

let sceneMap;
async function poll() {
  try {
    const s = await (await fetch('state', { cache: 'no-store' })).json();
    if (s.host && !loading) {
      const far = !world || s.map !== sceneMap || Math.abs(s.host[0] - (world.minX + world.maxX) / 2) > (world.maxX - world.minX) / 3
                         || Math.abs(s.host[2] - (world.minY + world.maxY) / 2) > (world.maxY - world.minY) / 3;
      if (far) {
        loading = true; sceneMap = s.map; $('status').textContent = 'читаю землю и тела вокруг…';
        fetch(`scene?x=${s.host[0]}&y=${s.host[2]}`, { cache: 'no-store' }).then(r => r.json()).then(buildPlace)
          .catch(() => { }).finally(() => loading = false);
      }
    }
    if (s.host && !meshLoading && Date.now() - meshAt > MESH_PERIOD) {
      meshLoading = true; meshAt = Date.now();
      fetch(`mesh?x=${s.host[0]}&y=${s.host[2]}`, { cache: 'no-store' }).then(r => r.json()).then(buildMesh)
        .catch(() => { }).finally(() => meshLoading = false);
    }
    drawState(s);
  } catch (e) { $('status').textContent = 'бот не отвечает: ' + e.message; }
  setTimeout(poll, PERIOD);
}
poll();
renderer.setAnimationLoop(() => { controls.update(); renderer.render(scene, camera); });
</script></body></html>
""";
}

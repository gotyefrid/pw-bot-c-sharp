using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Notes.Core.GameFiles;
using Notes.Core.World;
using Newtonsoft.Json;

namespace Notes.Core.Navigation;

/// <summary>
/// Отладка: «как бот видит место» в 3D для браузера (three.js). Неподвижное — земля и тела (<see cref="SceneJson"/>) — шлётся
/// раз на место; подвижное — перс, мобы, путь (<see cref="State"/>) — часто. Страница (<see cref="Page"/>) одна: со вшитым
/// снимком (Probe air) рисует его, без — сама спрашивает сервер бота (<see cref="LiveScene"/>).
/// Оси сцены: x — восток, y — вверх (высота), z = −y мира (север — от зрителя).
/// </summary>
public static class AirScene
{
    /// <summary>Подвижное: что сейчас вокруг перса и куда он летит.</summary>
    public sealed class State
    {
        [JsonProperty("host")] public float[]? Host { get; set; }
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("flying")] public bool Flying { get; set; }
        /// <summary>Перс в воде — как видит бот («стоит в воде, глубина 0,4 м», «плывёт…»); не в воде — null.</summary>
        [JsonProperty("water")] public string? Water { get; set; }
        [JsonProperty("status")] public string? Status { get; set; }
        [JsonProperty("mobs")] public List<Mob> Mobs { get; set; } = [];
        [JsonProperty("npcs")] public List<Npc> Npcs { get; set; } = [];
        [JsonProperty("items")] public List<Item> Items { get; set; } = [];
        [JsonProperty("pet")] public float[]? Pet { get; set; }
        [JsonProperty("goal")] public float[]? Goal { get; set; }
        [JsonProperty("goalName")] public string? GoalName { get; set; }
        [JsonProperty("path")] public List<float[]>? Path { get; set; }
        /// <summary>Повороты пути (если путь разбит на мелкие отрезки по земле); null — каждая точка пути — поворот.</summary>
        [JsonProperty("turns")] public List<float[]>? Turns { get; set; }
        [JsonProperty("info")] public string? Info { get; set; }
        [JsonProperty("dangers")] public List<float[]> Dangers { get; set; } = [];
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

    /// <summary>NPC — столб, который обходит путь по земле (<see cref="GroundPillar"/>): ноги, радиус и рост.</summary>
    public sealed class Npc
    {
        [JsonProperty("p")] public float[] P { get; set; } = [];
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("r")] public float Radius { get; set; }
        [JsonProperty("tall")] public float Tall { get; set; }
    }

    public sealed class Item
    {
        [JsonProperty("p")] public float[] P { get; set; } = [];
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("res")] public bool Resource { get; set; }
    }

    public static float[] Point(Position p) => [Round(p.X), Round(p.Height), Round(p.Y)];

    private static float Round(float v) => (float)Math.Round(v, 2);

    /// <summary>Подвижное из снимка мира: перс, мобы (агрессивные — с шаром агра), NPC (столбы обхода), пет, ресурсы и предметы.</summary>
    /// <param name="motion">Куда идут мобы: у идущего агр — «колбаса» вперёд по ходу, как его видит обход.</param>
    public static State FromWorld(WorldState w, float aggroMargin = 0, Travel.MobMotion? motion = null)
    {
        var state = new State
        {
            Host = Point(w.Host.Position),
            Name = w.Host.Name,
            Flying = w.Host.Flying == true,
            Time = w.Time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        };
        foreach (var n in w.Npcs.Where(n => n.Kind == NpcKind.Mob && !n.IsDead))
        {
            state.Mobs.Add(new Mob
            {
                P = Point(n.Position), Name = n.Name, Aggressive = n.Aggressive == true, AggroRadius = n.AggroRadius,
                AttacksUs = w.AttacksUs(n), Target = n.Wid == w.Host.TargetWid,
            });
        }
        state.Dangers = AirDanger.FromMobs(w.Npcs, aggroMargin, motion, w.Host.Position, w.Host.Flying == true ? w.Host.FlySpeed ?? PathPlanner.FlySpeed : w.Host.RunSpeed ?? 5.1f)
            .Select(d => new[] { Round(d.Center.X), Round(d.Center.Height), Round(d.Center.Y), d.Radius }).ToList();
        // NPC — ровно те столбы, что обходит путь по земле (кто из снимка столб и какой он — решает GroundPillar), с именем NPC
        foreach (var n in w.Npcs)
            foreach (var pillar in GroundPillar.FromNpcs([n]))
                state.Npcs.Add(new Npc { P = [Round(pillar.X), Round(pillar.Height), Round(pillar.Y)], Name = n.Name, Radius = pillar.Radius, Tall = pillar.Tall });
        if (w.Pet?.ActiveWid is { } pet and not 0 && w.Npcs.FirstOrDefault(n => n.Wid == pet) is { } p)
            state.Pet = Point(p.Position);
        foreach (var i in w.GroundItems)
            state.Items.Add(new Item { P = Point(i.Position), Name = i.Name, Resource = i.Kind != GroundItemKind.Item });
        return state;
    }

    /// <summary>Неподвижное в прямоугольнике: сетка высот земли (до ~250 узлов по стороне) и тела вершинами.</summary>
    public static string SceneJson(IAirSpace space, IReadOnlyList<ConvexBrush> brushes, float minX, float minY, float maxX, float maxY)
    {
        var ci = CultureInfo.InvariantCulture;
        string F(float v) => v.ToString("0.##", ci);

        var step = Math.Max(2f, Math.Max(maxX - minX, maxY - minY) / 250);
        var nx = (int)Math.Ceiling((maxX - minX) / step) + 1;
        var ny = (int)Math.Ceiling((maxY - minY) / step) + 1;
        var json = new StringBuilder();
        json.Append($"{{\"minX\":{F(minX)},\"minY\":{F(minY)},\"maxX\":{F(maxX)},\"maxY\":{F(maxY)},\"step\":{F(step)},\"nx\":{nx},\"ny\":{ny},\"ground\":[");
        for (var j = 0; j < ny; j++)
            for (var i = 0; i < nx; i++)
            {
                if (i + j > 0)
                    json.Append(',');
                json.Append(space.Ground(minX + i * step, minY + j * step) is { } g ? F(g) : "null");
            }
        // Вода: высота поверхности в узле, где она выше земли; иначе null
        json.Append("],\"water\":[");
        var water = space as IWaterSpace;
        for (var j = 0; j < ny; j++)
            for (var i = 0; i < nx; i++)
            {
                if (i + j > 0)
                    json.Append(',');
                float x = minX + i * step, y = minY + j * step;
                json.Append(water?.WaterSurface(x, y) is { } top && space.Ground(x, y) is { } g && top > g ? F(top) : "null");
            }
        json.Append("],\"brushes\":[");
        var first = true;
        foreach (var b in brushes)
        {
            if (!first)
                json.Append(',');
            first = false;
            json.Append('[').Append(string.Join(",", Corners(b).Select(c => $"{F(c.X)},{F(c.H)},{F(c.Y)}"))).Append(']');
        }
        json.Append("]}");
        return json.ToString();
    }

    /// <summary>
    /// Линия пути для показа: по земле — по полу, как идёт перс (через 2 м и на каждом уступе: по пандусу на плиту, по мосту, под
    /// ним — на своём этаже, чтобы не шла сквозь холм и под площадкой), на <see cref="LineLift"/> над ним; прыжок — прямой от места
    /// прыжка до посадки; в воздухе — как есть.
    /// </summary>
    public static List<Position> Line(PlannedPath path, IAirSpace space)
    {
        if (path.Mode == PathMode.Air || path.Points.Count == 0)
            return path.Points.ToList();
        var line = new List<Position> { Lift(path.Points[0]) };
        for (var i = 1; i < path.Points.Count; i++)
        {
            var a = path.Points[i - 1];
            var b = path.Points[i];
            if (!path.Jumps.ContainsKey(i - 1))
            {
                // Пол — от ног в начале отрезка: шагом вверх не выше уступа, вниз — на любой (как ход по прямой у пути)
                var steps = Math.Max(1, (int)Math.Ceiling(a.HorizontalDistanceTo(b) / LineStep));
                var h = a.Height;
                var shown = h;
                for (var k = 1; k < steps; k++)
                {
                    float x = a.X + (b.X - a.X) * k / steps, y = a.Y + (b.Y - a.Y) * k / steps;
                    h = space.SupportAt(x, y, h)?.Height ?? space.Ground(x, y) ?? h;
                    if (k % LineEvery == 0 || Math.Abs(h - shown) > 0.2f)
                    {
                        line.Add(new Position(x, h + LineLift, y));
                        shown = h;
                    }
                }
            }
            line.Add(Lift(b));
        }
        return line;
    }

    /// <summary>Линия пути по земле — на столько выше пола, м (чтобы не тонула в нём).</summary>
    public const float LineLift = 0.3f;

    // Пол под линией — через полметра (пандус 50° за шаг — не выше уступа), в линию — каждая четвёртая точка и уступы
    private const float LineStep = 0.5f;
    private const int LineEvery = 4;

    private static Position Lift(Position p) => new(p.X, p.Height + LineLift, p.Y);

    /// <summary>Страница со вшитым снимком (неподвижное + подвижное) — файл для Probe.</summary>
    public static string SnapshotPage(string sceneJson, State state)
        => Page.Replace("/*SNAPSHOT*/null", $"{{\"scene\":{sceneJson},\"state\":{JsonConvert.SerializeObject(state)}}}");

    // Вершины выпуклого тела: пересечения троек плоскостей, лежащие внутри (с допуском)
    internal static IEnumerable<(float X, float H, float Y)> Corners(ConvexBrush b)
    {
        var planes = b.Planes;
        var result = new List<(float, float, float)>();
        for (var i = 0; i < planes.Count; i++)
            for (var j = i + 1; j < planes.Count; j++)
                for (var k = j + 1; k < planes.Count; k++)
                    if (Solve(planes[i], planes[j], planes[k]) is { } p && b.Contains(p.X, p.H, p.Y, 0.05f))
                        result.Add(p);
        // Плоскостей мало (тело — только коробка) — углы коробки
        if (result.Count < 4)
            foreach (var x in new[] { b.MinX, b.MaxX })
                foreach (var h in new[] { b.MinHeight, b.MaxHeight })
                    foreach (var y in new[] { b.MinY, b.MaxY })
                        result.Add((x, h, y));
        return result;
    }

    private static (float X, float H, float Y)? Solve(ConvexBrush.Plane a, ConvexBrush.Plane b, ConvexBrush.Plane c)
    {
        double det = a.NX * (b.NH * c.NY - b.NY * c.NH) - a.NH * (b.NX * c.NY - b.NY * c.NX) + a.NY * (b.NX * c.NH - b.NH * c.NX);
        if (Math.Abs(det) < 1e-6)
            return null;
        double x = (a.D * (b.NH * c.NY - b.NY * c.NH) - a.NH * (b.D * c.NY - b.NY * c.D) + a.NY * (b.D * c.NH - b.NH * c.D)) / det;
        double h = (a.NX * (b.D * c.NY - b.NY * c.D) - a.D * (b.NX * c.NY - b.NY * c.NX) + a.NY * (b.NX * c.D - b.D * c.NX)) / det;
        double y = (a.NX * (b.NH * c.D - b.D * c.NH) - a.NH * (b.NX * c.D - b.D * c.NX) + a.D * (b.NX * c.NH - b.NH * c.NX)) / det;
        return ((float)x, (float)h, (float)y);
    }

    /// <summary>
    /// Страница просмотра. Снимок вшит — рисует его; нет — раз в <c>PERIOD</c> мс спрашивает /state, а землю и тела — /scene,
    /// когда перс ушёл от середины загруженного места дальше трети его ширины.
    /// </summary>
    public const string Page = """
<!doctype html>
<html lang="ru"><head><meta charset="utf-8"><title>Как видит бот</title>
<style>
 html,body{margin:0;height:100%;background:#1b1f24;color:#dde;font:13px system-ui,sans-serif;overflow:hidden}
 #info{position:absolute;left:12px;top:10px;background:#000b;padding:8px 10px;border-radius:6px;max-width:64ch;line-height:1.5}
 #info label{cursor:pointer;user-select:none}
 .k{display:inline-block;width:10px;height:10px;border-radius:2px;margin-right:4px;vertical-align:-1px}
 #tip{position:absolute;pointer-events:none;background:#000c;padding:3px 6px;border-radius:4px;display:none}
</style>
<script type="importmap">{"imports":{"three":"https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js","three/addons/":"https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/"}}</script>
</head><body><div id="info"><b id="head">загрузка…</b><br><span id="status"></span><br>
<span class="k" style="background:#3ddc84"></span>перс <span class="k" style="background:#ff5252"></span>куда
<span class="k" style="background:#ffd54f"></span>умный путь <span class="k" style="background:#888"></span>прямая
<span class="k" style="background:#c77dff"></span>камни, дома, деревья <span class="k" style="background:#2196f3"></span>вода<br>
<span class="k" style="background:#ff7043"></span>агрессивный (шар — его агр) <span class="k" style="background:#90caf9"></span>мирный
<span class="k" style="background:#e53935"></span>бьёт нас <span class="k" style="background:#4dd0e1"></span>пет <span class="k" style="background:#a1887f"></span>ресурс
<span class="k" style="background:#f06292"></span>NPC (столб — его обходит путь)<br>
<label><input type="checkbox" id="follow" checked> следить за персом</label> &nbsp;
<label><input type="checkbox" id="bodies" checked> тела</label> &nbsp;
<label><input type="checkbox" id="water" checked> вода</label> &nbsp;
<label><input type="checkbox" id="spheres" checked> шары агра</label> &nbsp;
<label><input type="checkbox" id="margin"> с запасом обхода</label><br>
<small>Мышь: левая — крутить, правая — сдвиг, колесо — ближе. Север — от вас.</small></div><div id="tip"></div>
<script type="module">
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { ConvexGeometry } from 'three/addons/geometries/ConvexGeometry.js';
const SNAPSHOT = /*SNAPSHOT*/null;
const PERIOD = 250;
const V = (x, h, y) => new THREE.Vector3(x, h, -y);
const VP = p => V(p[0], p[1], p[2]);
const $ = id => document.getElementById(id);

const scene = new THREE.Scene();
scene.background = new THREE.Color(0x1b1f24);
const camera = new THREE.PerspectiveCamera(55, innerWidth / innerHeight, 0.5, 20000);
const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setSize(innerWidth, innerHeight); renderer.setPixelRatio(devicePixelRatio);
document.body.appendChild(renderer.domElement);
scene.add(new THREE.HemisphereLight(0xffffff, 0x334455, 1.6));
const sun = new THREE.DirectionalLight(0xffffff, 1.2); sun.position.set(300, 500, 200); scene.add(sun);
const controls = new OrbitControls(camera, renderer.domElement);
addEventListener('resize', () => { camera.aspect = innerWidth / innerHeight; camera.updateProjectionMatrix(); renderer.setSize(innerWidth, innerHeight); });

// ── Неподвижное: земля и тела ──
let world = null, worldGroup = null, bodiesGroup = null, waterGroup = null, loading = false;
function groundAt(x, y) {
  if (!world) return null;
  const i = Math.round((x - world.minX) / world.step), j = Math.round((y - world.minY) / world.step);
  if (i < 0 || j < 0 || i >= world.nx || j >= world.ny) return null;
  return world.ground[j * world.nx + i];
}
function buildWorld(w) {
  if (worldGroup) { scene.remove(worldGroup); worldGroup.traverse(o => o.geometry && o.geometry.dispose()); }
  world = w; worldGroup = new THREE.Group(); bodiesGroup = new THREE.Group();
  let lo = Infinity, hi = -Infinity;
  for (const g of w.ground) if (g !== null) { lo = Math.min(lo, g); hi = Math.max(hi, g); }
  const geo = new THREE.BufferGeometry(), pos = [], col = [], idx = [];
  for (let j = 0; j < w.ny; j++) for (let i = 0; i < w.nx; i++) {
    const g = w.ground[j * w.nx + i] ?? lo;
    const p = V(w.minX + i * w.step, g, w.minY + j * w.step); pos.push(p.x, p.y, p.z);
    const t = (g - lo) / Math.max(1, hi - lo);
    const c = new THREE.Color().setHSL(0.33 - 0.25 * t, 0.45, 0.22 + 0.45 * t); col.push(c.r, c.g, c.b);
  }
  for (let j = 0; j < w.ny - 1; j++) for (let i = 0; i < w.nx - 1; i++) {
    const a = j * w.nx + i, b = a + 1, c = a + w.nx, d = c + 1; idx.push(a, c, b, b, c, d);
  }
  geo.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
  geo.setAttribute('color', new THREE.Float32BufferAttribute(col, 3));
  geo.setIndex(idx); geo.computeVertexNormals();
  worldGroup.add(new THREE.Mesh(geo, new THREE.MeshLambertMaterial({ vertexColors: true, side: THREE.DoubleSide })));
  worldGroup.add(new THREE.LineSegments(new THREE.WireframeGeometry(geo), new THREE.LineBasicMaterial({ color: 0x000000, transparent: true, opacity: 0.07 })));
  const mat = new THREE.MeshLambertMaterial({ color: 0xc77dff, transparent: true, opacity: 0.75 });
  for (const b of w.brushes) {
    const pts = []; for (let k = 0; k < b.length; k += 3) pts.push(V(b[k], b[k + 1], b[k + 2]));
    try { bodiesGroup.add(new THREE.Mesh(new ConvexGeometry(pts), mat)); } catch (e) { }
  }
  bodiesGroup.visible = $('bodies').checked;
  worldGroup.add(bodiesGroup);
  // Вода — полупрозрачная гладь на высоте поверхности: клетки, у которых вода во всех четырёх углах
  waterGroup = new THREE.Group();
  if (w.water) {
    const wg = new THREE.BufferGeometry(), wp = [], wi = [], at = new Map();
    const node = (i, j) => {
      const k = j * w.nx + i;
      if (!at.has(k)) { const p = V(w.minX + i * w.step, w.water[k], w.minY + j * w.step); at.set(k, wp.length / 3); wp.push(p.x, p.y, p.z); }
      return at.get(k);
    };
    for (let j = 0; j < w.ny - 1; j++) for (let i = 0; i < w.nx - 1; i++) {
      const a = j * w.nx + i;
      if (w.water[a] === null || w.water[a + 1] === null || w.water[a + w.nx] === null || w.water[a + w.nx + 1] === null) continue;
      const na = node(i, j), nb = node(i + 1, j), nc = node(i, j + 1), nd = node(i + 1, j + 1);
      wi.push(na, nc, nb, nb, nc, nd);
    }
    if (wi.length) {
      wg.setAttribute('position', new THREE.Float32BufferAttribute(wp, 3)); wg.setIndex(wi); wg.computeVertexNormals();
      waterGroup.add(new THREE.Mesh(wg, new THREE.MeshLambertMaterial({ color: 0x2196f3, transparent: true, opacity: 0.45, side: THREE.DoubleSide, depthWrite: false })));
    }
  }
  waterGroup.visible = $('water').checked;
  worldGroup.add(waterGroup);
  scene.add(worldGroup);
}
$('bodies').onchange = () => { if (bodiesGroup) bodiesGroup.visible = $('bodies').checked; };
$('water').onchange = () => { if (waterGroup) waterGroup.visible = $('water').checked; };

// ── Подвижное: пересобирается на каждый ответ ──
let dyn = null, firstView = true, lastHost = null;
const tipItems = [];
function ball(g, p, r, c, opacity) {
  const m = new THREE.Mesh(new THREE.SphereGeometry(r, 16, 12), new THREE.MeshLambertMaterial({ color: c, transparent: opacity < 1, opacity }));
  m.position.copy(VP(p)); g.add(m); return m;
}
function line(g, pts, c, dashed) {
  const geo = new THREE.BufferGeometry().setFromPoints(pts.map(VP));
  const m = dashed ? new THREE.LineDashedMaterial({ color: c, dashSize: 3, gapSize: 2 }) : new THREE.LineBasicMaterial({ color: c });
  const l = new THREE.Line(geo, m); if (dashed) l.computeLineDistances(); g.add(l);
}
function drawState(s) {
  if (dyn) { scene.remove(dyn); dyn.traverse(o => { o.geometry && o.geometry.dispose(); o.material && o.material.dispose(); }); }
  dyn = new THREE.Group(); tipItems.length = 0;
  $('head').textContent = (s.name || '') + (s.time ? ' · ' + s.time : '') + (s.flying ? ' · в полёте' : s.water ? ' · ' + s.water : ' · на земле');
  $('status').textContent = [s.status, s.info].filter(Boolean).join(' · ');
  if (s.host) {
    const h = ball(dyn, s.host, 1.4, 0x3ddc84, 1); tipItems.push([h, s.name || 'перс']);
    const g = groundAt(s.host[0], s.host[2]); if (g !== null && s.host[1] - g > 1) line(dyn, [s.host, [s.host[0], g, s.host[2]]], 0x3ddc84, true);
  }
  if (s.pet) tipItems.push([ball(dyn, s.pet, 0.9, 0x4dd0e1, 1), 'пет']);
  for (const it of s.items) {
    const m = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshLambertMaterial({ color: it.res ? 0xa1887f : 0xfff59d }));
    m.position.copy(VP(it.p)).add(new THREE.Vector3(0, 0.5, 0)); dyn.add(m); tipItems.push([m, it.name]);
  }
  for (const m of s.mobs) {
    const c = m.us ? 0xe53935 : m.aggr ? 0xff7043 : 0x90caf9;
    const cone = new THREE.Mesh(new THREE.ConeGeometry(0.9, 2.6, 8), new THREE.MeshLambertMaterial({ color: c }));
    cone.position.copy(VP(m.p)).add(new THREE.Vector3(0, 1.3, 0)); dyn.add(cone);
    tipItems.push([cone, m.name + (m.aggr ? ` (агр ${m.r} м)` : '') + (m.us ? ' — бьёт нас' : '') + (m.target ? ' — цель' : '')]);
    if (m.target) { const r = new THREE.Mesh(new THREE.TorusGeometry(1.6, 0.15, 6, 24), new THREE.MeshBasicMaterial({ color: 0xffffff })); r.rotation.x = Math.PI / 2; r.position.copy(VP(m.p)).add(new THREE.Vector3(0, 0.2, 0)); dyn.add(r); }
  }
  // NPC — столб, как его обходит путь по земле: круг радиуса r у ног и рост tall вверх
  for (const n of (s.npcs || [])) {
    const pillar = new THREE.Mesh(new THREE.CylinderGeometry(n.r, n.r, n.tall, 16), new THREE.MeshLambertMaterial({ color: 0xf06292 }));
    pillar.position.copy(VP(n.p)).add(new THREE.Vector3(0, n.tall / 2, 0)); dyn.add(pillar);
    tipItems.push([pillar, 'NPC: ' + (n.name || '')]);
  }
  // Шар агра — настоящий радиус агра моба, где он стоит; «с запасом» — как обходит бот: агр + запас из настроек, у идущего
  // моба — цепочка шаров вперёд по ходу (сеткой, чтобы под ней был виден настоящий)
  if ($('spheres').checked)
    for (const m of s.mobs) {
      if (!m.aggr || !(m.r > 0)) continue;
      const sphere = new THREE.Mesh(new THREE.SphereGeometry(m.r, 24, 16), new THREE.MeshLambertMaterial({ color: 0xff7043, transparent: true, opacity: 0.16, depthWrite: false }));
      sphere.position.copy(VP(m.p)); dyn.add(sphere);
    }
  if ($('margin').checked)
    for (const [x, h, y, r] of s.dangers) {
      const m = new THREE.Mesh(new THREE.SphereGeometry(r, 24, 16), new THREE.MeshBasicMaterial({ color: 0xffab91, wireframe: true, transparent: true, opacity: 0.25, depthWrite: false }));
      m.position.copy(V(x, h, y)); dyn.add(m);
    }
  if (s.goal) {
    tipItems.push([ball(dyn, s.goal, 1.2, 0xff5252, 1), 'куда: ' + (s.goalName || '')]);
    if (s.host) line(dyn, [s.host, s.goal], 0x888888, true);
  }
  if (s.path && s.path.length > 1) {
    const curve = new THREE.CatmullRomCurve3(s.path.map(VP), false, 'catmullrom', 0);
    dyn.add(new THREE.Mesh(new THREE.TubeGeometry(curve, s.path.length * 30, 0.5, 6, false), new THREE.MeshBasicMaterial({ color: 0xffd54f })));
    for (const p of (s.turns || s.path.slice(1, -1))) ball(dyn, p, 0.8, 0xffd54f, 1);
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

async function poll() {
  try {
    const s = await (await fetch('state', { cache: 'no-store' })).json();
    if (s.host && !loading) {
      const far = !world || Math.abs(s.host[0] - (world.minX + world.maxX) / 2) > (world.maxX - world.minX) / 3
                         || Math.abs(s.host[2] - (world.minY + world.maxY) / 2) > (world.maxY - world.minY) / 3;
      if (far) {
        loading = true; $('status').textContent = 'читаю землю и тела вокруг…';
        fetch(`scene?x=${s.host[0]}&y=${s.host[2]}`, { cache: 'no-store' }).then(r => r.json()).then(buildWorld)
          .catch(() => { }).finally(() => loading = false);
      }
    }
    drawState(s);
  } catch (e) { $('status').textContent = 'бот не отвечает: ' + e.message; }
  setTimeout(poll, PERIOD);
}

if (SNAPSHOT) { buildWorld(SNAPSHOT.scene); drawState(SNAPSHOT.state); $('follow').checked = false; }
else poll();
// Живая картинка перерисуется сама на следующем опросе; снимок — сразу
$('spheres').onchange = $('margin').onchange = () => { if (SNAPSHOT) drawState(SNAPSHOT.state); };
renderer.setAnimationLoop(() => { controls.update(); renderer.render(scene, camera); });
</script></body></html>
""";
}

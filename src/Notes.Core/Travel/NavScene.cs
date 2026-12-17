using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Отладка нового пути в 3D для браузера (three.js): рельеф, вода, тела, многоугольники сетки цветом по виду пола, препятствия
/// (NPC, агр, места застреваний), переходы (связавшиеся — цветом вида, нет — серым), путь с точками; отрезок-переход пути — дугой
/// прыжка или ступенькой «бег + отвес» спуска. Страница одна, снимок вшит в неё. Оси сцены: x — восток, y — высота,
/// z = −y мира (север — от зрителя).
/// </summary>
public static class NavScene
{
    /// <summary>Страница со снимком прямоугольника мира.</summary>
    /// <param name="links">Переходы сетки в прямоугольнике (<see cref="NavMap.Links"/>); null — не показывать.</param>
    public static string Page(IMapGeometry map, float minX, float minY, float maxX, float maxY, IEnumerable<NavPolygon> polygons,
        IEnumerable<NavObstacleShape> obstacles, NavRoute? route, Position from, Position to, string info, IEnumerable<NavLinkState>? links = null)
    {
        var json = new StringBuilder("{");
        AppendPlace(json, map, minX, minY, maxX, maxY);
        json.Append(',');
        AppendMesh(json, polygons, obstacles, links);
        var points = route?.Points ?? [];
        json.Append(",\"path\":[");
        json.Append(string.Join(",", points.Select(p => $"[{F(p.At.X)},{F(p.At.Height)},{F(p.At.Y)},{(int)p.Area}]")));
        json.Append("],\"arcs\":[");
        json.Append(string.Join(",", PathArcs(points, (map as MapFiles)?.Jumps).Select(a => $"[{string.Join(",", a.Select(F))}]")));
        json.Append($"],\"from\":[{F(from.X)},{F(from.Height)},{F(from.Y)}],\"to\":[{F(to.X)},{F(to.Height)},{F(to.Y)}],");
        json.Append($"\"info\":\"{info.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n")}\"}}");
        return Html.Replace("/*SCENE*/null", json.ToString());
    }

    /// <summary>
    /// Неподвижное в прямоугольнике (поля JSON без скобок): границы, шаг и число узлов, рельеф и вода узлами (до ~250 на сторону),
    /// тела вершинами (первое число — 1 у дерева).
    /// </summary>
    internal static void AppendPlace(StringBuilder json, IMapGeometry map, float minX, float minY, float maxX, float maxY)
    {
        var step = Math.Max(map.GroundStep, Math.Max(maxX - minX, maxY - minY) / 250);
        int nx = (int)Math.Ceiling((maxX - minX) / step) + 1, ny = (int)Math.Ceiling((maxY - minY) / step) + 1;
        json.Append($"\"minX\":{F(minX)},\"minY\":{F(minY)},\"maxX\":{F(maxX)},\"maxY\":{F(maxY)},\"step\":{F(step)},\"nx\":{nx},\"ny\":{ny},\"ground\":[");
        Grid((x, y) => map.GroundAt(x, y));
        // Вода — высота поверхности там, где она выше земли
        json.Append("],\"water\":[");
        Grid((x, y) => map.WaterSurfaceAt(x, y) is { } w && map.GroundAt(x, y) is { } g && w > g ? w : null);
        json.Append("],\"bodies\":[");
        json.Append(string.Join(",", map.BodiesIn(minX, minY, maxX, maxY)
            .Select(b => (Tree: b.Kind == GameFiles.BrushKind.Tree, Corners: b.Corners()))
            .Where(b => b.Corners.Count >= 4)
            .Select(b => $"[{(b.Tree ? 1 : 0)},{string.Join(",", b.Corners.Select(c => $"{F(c.X)},{F(c.H)},{F(c.Y)}"))}]")));
        json.Append(']');

        void Grid(Func<float, float, float?> value)
        {
            for (var j = 0; j < ny; j++)
                for (var i = 0; i < nx; i++)
                {
                    if (i + j > 0)
                        json.Append(',');
                    json.Append(value(minX + i * step, minY + j * step) is { } v ? F(v) : "null");
                }
        }
    }

    /// <summary>
    /// Сетка, препятствия и переходы (поля JSON без скобок): многоугольники — вид пола и вершины; препятствия — x, h, y, радиус, рост,
    /// вид, коробка; переходы — вид пола перехода (5…9), связались ли начало и конец (1/0), линия (<see cref="Arc"/>).
    /// </summary>
    internal static void AppendMesh(StringBuilder json, IEnumerable<NavPolygon> polygons, IEnumerable<NavObstacleShape> obstacles,
        IEnumerable<NavLinkState>? links = null)
    {
        json.Append("\"polys\":[");
        json.Append(string.Join(",", polygons.Select(p => $"[{(int)p.Area},{string.Join(",", p.Points.Select(F))}]")));
        json.Append("],\"obstacles\":[");
        json.Append(string.Join(",", obstacles.Select(o => $"[{F(o.X)},{F(o.H)},{F(o.Y)},{F(o.Radius)},{F(o.Height)},{(int)o.Area},{(o.Box ? 1 : 0)}]")));
        json.Append("],\"links\":[");
        json.Append(string.Join(",", (links ?? []).Select(s =>
        {
            var l = s.Link;
            var line = Arc(l.Kind, new Position(l.FromX, l.FromH, l.FromY), new Position(l.ToX, l.ToH, l.ToY));
            return $"[{(int)NavLink.AreaOf(l.Kind)},{(s.Start ? 1 : 0)},{(s.End ? 1 : 0)},{string.Join(",", line.Select(F))}]";
        })));
        json.Append(']');
    }

    /// <summary>Отрезки-переходы пути: номер точки начала перехода, затем линия до следующей точки (<see cref="Arc"/>).</summary>
    internal static IEnumerable<float[]> PathArcs(IReadOnlyList<NavPoint> points, JumpArc? arc = null)
    {
        for (var i = 0; i + 1 < points.Count; i++)
            if (NavLink.KindOf(points[i].Area) is { } kind)
                yield return [i, .. Arc(kind, points[i].At, points[i + 1].At, arc)];
    }

    /// <summary>
    /// Линия перехода для картинки, x, h, y подряд: прыжок — дуга <see cref="JumpArc"/> (вперёд бегом, над местом — отвесно), спуск —
    /// бег с края на высоте старта и отвесное падение. <paramref name="arc"/> — дуга карты (null — обычная).
    /// </summary>
    internal static float[] Arc(NavLinkKind kind, Position from, Position to, JumpArc? arc = null)
    {
        arc ??= JumpArc.Normal;
        if (kind == NavLinkKind.Descent)
            return [from.X, from.Height, from.Y, to.X, from.Height, to.Y, to.X, to.Height, to.Y];
        // Место выше вершины дуги — такой переход не годен: прямой
        if (arc.LandTime(to.Height - from.Height, kind) is not { } end)
            return [from.X, from.Height, from.Y, to.X, to.Height, to.Y];
        float dx = to.X - from.X, dy = to.Y - from.Y;
        var flat = (float)Math.Sqrt(dx * dx + dy * dy);
        // Вперёд — бег; не долетит бегом за время дуги — быстрее: картинка, не физика
        var speed = Math.Max(NavCosts.RunSpeed, flat / end);
        const int steps = 16;
        var line = new float[(steps + 1) * 3];
        for (var i = 0; i < steps; i++)
        {
            var t = end * i / steps;
            var k = flat < 0.01f ? 1 : Math.Min(1, speed * t / flat);
            (line[i * 3], line[i * 3 + 1], line[i * 3 + 2]) = (from.X + dx * k, from.Height + arc.Height(t, kind), from.Y + dy * k);
        }
        (line[steps * 3], line[steps * 3 + 1], line[steps * 3 + 2]) = (to.X, to.Height, to.Y);
        return line;
    }

    internal static string F(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private const string Html = """
<!doctype html>
<html lang="ru"><head><meta charset="utf-8"><title>Навсетка: путь</title>
<style>
 html,body{margin:0;height:100%;background:#1b1f24;color:#dde;font:13px system-ui,sans-serif;overflow:hidden}
 #info{position:absolute;left:12px;top:10px;background:#000b;padding:8px 10px;border-radius:6px;max-width:72ch;line-height:1.5;white-space:pre-wrap}
 .k{display:inline-block;width:10px;height:10px;border-radius:2px;margin-right:4px;vertical-align:-1px}
 label{cursor:pointer;user-select:none}
</style>
<script type="importmap">{"imports":{"three":"https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js","three/addons/":"https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/"}}</script>
</head><body><div id="info"><span id="text"></span>
<span class="k" style="background:#4caf50"></span>земля <span class="k" style="background:#2196f3"></span>вода <span class="k" style="background:#ffb300"></span>полоса у стен <span class="k" style="background:#e53935"></span>агр
<span class="k" style="background:#c77dff"></span>тела <span class="k" style="background:#f06292"></span>запрет (NPC, застревание) <span class="k" style="background:#fff"></span>путь
переходы: <span class="k" style="background:#18ffff"></span>спуск <span class="k" style="background:#e040fb"></span>прыжок <span class="k" style="background:#7c4dff"></span>двойной <span class="k" style="background:#eeff41"></span>по склону <span class="k" style="background:#9e9e9e"></span>не связался
<label><input type="checkbox" id="mesh" checked> сетка</label> <label><input type="checkbox" id="links" checked> переходы</label> <label><input type="checkbox" id="bodies" checked> тела</label> <label><input type="checkbox" id="ground" checked> рельеф</label>
<small>Мышь: левая — крутить, правая — сдвиг, колесо — ближе. Север — от вас.</small></div>
<script type="module">
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { ConvexGeometry } from 'three/addons/geometries/ConvexGeometry.js';
const S = /*SCENE*/null;
const V = (x, h, y) => new THREE.Vector3(x, h, -y);
const $ = id => document.getElementById(id);
const AREA = { 1: 0x4caf50, 2: 0x2196f3, 3: 0xffb300, 4: 0xe53935, 5: 0x18ffff, 6: 0xe040fb, 7: 0x7c4dff, 8: 0xeeff41, 9: 0xff9100 };
const UNLINKED = 0x9e9e9e;
const points = (a, from, lift) => { const v = []; for (let k = from; k + 2 < a.length; k += 3) v.push(V(a[k], a[k + 1] + lift, a[k + 2])); return v; };
const scene = new THREE.Scene(); scene.background = new THREE.Color(0x1b1f24);
const camera = new THREE.PerspectiveCamera(55, innerWidth / innerHeight, 0.3, 20000);
const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setSize(innerWidth, innerHeight); renderer.setPixelRatio(devicePixelRatio); document.body.appendChild(renderer.domElement);
scene.add(new THREE.HemisphereLight(0xffffff, 0x334455, 1.6));
const sun = new THREE.DirectionalLight(0xffffff, 1.0); sun.position.set(300, 500, 200); scene.add(sun);
const controls = new OrbitControls(camera, renderer.domElement);
addEventListener('resize', () => { camera.aspect = innerWidth / innerHeight; camera.updateProjectionMatrix(); renderer.setSize(innerWidth, innerHeight); });
$('text').textContent = S.info + '\n';

// Рельеф и вода — сеткой узлов
function grid(values, color, opacity) {
  const geo = new THREE.BufferGeometry(), pos = [], idx = [];
  for (let j = 0; j < S.ny; j++) for (let i = 0; i < S.nx; i++) { const p = V(S.minX + i * S.step, values[j * S.nx + i] ?? -1e4, S.minY + j * S.step); pos.push(p.x, p.y, p.z); }
  for (let j = 0; j < S.ny - 1; j++) for (let i = 0; i < S.nx - 1; i++) {
    const a = j * S.nx + i, b = a + 1, c = a + S.nx, d = c + 1;
    if ([a, b, c, d].some(k => values[k] === null)) continue;
    idx.push(a, c, b, b, c, d);
  }
  geo.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3)); geo.setIndex(idx); geo.computeVertexNormals();
  return new THREE.Mesh(geo, new THREE.MeshLambertMaterial({ color, transparent: opacity < 1, opacity, side: THREE.DoubleSide, depthWrite: opacity >= 1 }));
}
const ground = grid(S.ground, 0x6d7a5a, 1); scene.add(ground);
scene.add(grid(S.water, 0x2196f3, 0.35));
const bodies = new THREE.Group(); scene.add(bodies);
const bodyMat = [new THREE.MeshLambertMaterial({ color: 0xc77dff, transparent: true, opacity: 0.55 }), new THREE.MeshLambertMaterial({ color: 0x2e7d32, transparent: true, opacity: 0.45 })];
for (const b of S.bodies) {
  const pts = []; for (let k = 1; k < b.length; k += 3) pts.push(V(b[k], b[k + 1], b[k + 2]));
  try { bodies.add(new THREE.Mesh(new ConvexGeometry(pts), bodyMat[b[0]])); } catch (e) { }
}

// Сетка: многоугольники веером, чуть выше пола; края — линиями
const mesh = new THREE.Group(); scene.add(mesh);
const byArea = {}, edges = [];
for (const p of S.polys) {
  const a = p[0], v = []; for (let k = 1; k < p.length; k += 3) v.push(V(p[k], p[k + 1] + 0.05, p[k + 2]));
  const t = byArea[a] ??= [];
  for (let k = 1; k + 1 < v.length; k++) t.push(v[0], v[k], v[k + 1]);
  for (let k = 0; k < v.length; k++) edges.push(v[k], v[(k + 1) % v.length]);
}
for (const a in byArea) {
  const geo = new THREE.BufferGeometry().setFromPoints(byArea[a]);
  mesh.add(new THREE.Mesh(geo, new THREE.MeshBasicMaterial({ color: AREA[a] ?? 0x999999, transparent: true, opacity: 0.45, side: THREE.DoubleSide, depthWrite: false })));
}
mesh.add(new THREE.LineSegments(new THREE.BufferGeometry().setFromPoints(edges), new THREE.LineBasicMaterial({ color: 0x000000, transparent: true, opacity: 0.35 })));

// Препятствия — цилиндры или коробки по осям (NPC) от ног
for (const [x, h, y, r, tall, area, box] of S.obstacles) {
  const m = new THREE.Mesh(box ? new THREE.BoxGeometry(2 * r, tall, 2 * r) : new THREE.CylinderGeometry(r, r, tall, 24, 1, area !== 0),
    new THREE.MeshLambertMaterial({ color: area === 4 ? 0xe53935 : 0xf06292, transparent: true, opacity: area === 4 ? 0.15 : 0.6, side: THREE.DoubleSide, depthWrite: false }));
  m.position.copy(V(x, h + tall / 2, y)); scene.add(m);
}

// Переходы сетки: линия цветом вида, начало или конец не связался — серая
const links = new THREE.Group(); scene.add(links);
for (const l of S.links)
  links.add(new THREE.Line(new THREE.BufferGeometry().setFromPoints(points(l, 3, 0.15)), new THREE.LineBasicMaterial({ color: l[1] && l[2] ? AREA[l[0]] : UNLINKED, transparent: true, opacity: 0.7 })));

// Путь: отрезки цветом вида пола, переход — его дугой; точки — шарики; откуда — зелёный, куда — красный
function ball(p, r, color) { const m = new THREE.Mesh(new THREE.SphereGeometry(r, 16, 12), new THREE.MeshLambertMaterial({ color })); m.position.copy(V(p[0], p[1], p[2])); scene.add(m); }
const arcs = {}; for (const a of S.arcs) arcs[a[0]] = points(a, 1, 0.3);
for (let i = 1; i < S.path.length; i++) {
  const a = S.path[i - 1], b = S.path[i];
  const geo = new THREE.BufferGeometry().setFromPoints(arcs[i - 1] ?? [V(a[0], a[1] + 0.3, a[2]), V(b[0], b[1] + 0.3, b[2])]);
  scene.add(new THREE.Line(geo, new THREE.LineBasicMaterial({ color: a[3] === 1 ? 0xffffff : AREA[a[3]] ?? 0xffffff })));
}
for (const p of S.path) ball([p[0], p[1] + 0.3, p[2]], 0.35, 0xffffff);
ball(S.from, 0.9, 0x3ddc84); ball(S.to, 0.9, 0xff5252);
scene.add(new THREE.Line(new THREE.BufferGeometry().setFromPoints([V(...S.from), V(...S.to)]), new THREE.LineDashedMaterial({ color: 0x888888, dashSize: 3, gapSize: 2 })).computeLineDistances());

const c = V(...S.from); camera.position.copy(c).add(new THREE.Vector3(-40, 60, 90)); controls.target.copy(c);
$('mesh').onchange = () => mesh.visible = $('mesh').checked;
$('links').onchange = () => links.visible = $('links').checked;
$('bodies').onchange = () => bodies.visible = $('bodies').checked;
$('ground').onchange = () => ground.visible = $('ground').checked;
renderer.setAnimationLoop(() => { controls.update(); renderer.render(scene, camera); });
</script></body></html>
""";
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Полётный путь в обход рельефа, камней, домов, деревьев (и агра мобов) и 3D-картинка того, как бот видит место: файл .html,
/// открыть в браузере (крутить мышью). Без клиента — по координатам мира; с «here» — от перса, мобы вокруг — шары агра.
/// </summary>
internal static class AirCommand
{
    public const string Usage =
        "  air X1 Y1 H1 X2 Y2 H2 [файл.html] [--game папка element]  полётный путь между точками мира (x, y, высота) в обход\n"
        + "            рельефа, камней, домов и деревьев; рисует 3D-сцену в .html (открыть в браузере). Клиент не нужен;\n"
        + "  air here X2 Y2 H2 [файл.html] [--mobs [запас м]] [--climb N]  от перса (клиент запущен); --mobs — облетать агр\n"
        + "            агрессивных мобов вокруг (шары радиуса агра + запас, 5 м); --climb — цена метра вверх (2,5)";

    public static int Run(ServerProfile profile, string[] args)
    {
        var words = new List<string>();
        string? gameDir = null;
        float? mobs = null;
        var climb = new AirPathOptions().ClimbCost;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game" when i + 1 < args.Length:
                    gameDir = args[++i];
                    break;
                case "--server" when i + 1 < args.Length:
                    i++;
                    break;
                case "--climb" when i + 1 < args.Length:
                    climb = Number(args[++i]) ?? climb;
                    break;
                case "--mobs":
                    mobs = 5f;
                    if (i + 1 < args.Length && Number(args[i + 1]) is { } m && m < 100)
                    {
                        mobs = m;
                        i++;
                    }
                    break;
                default:
                    words.Add(args[i]);
                    break;
            }
        }

        var file = words.FirstOrDefault(w => w.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) ?? "air.html";
        var here = words.FirstOrDefault() == "here";
        var numbers = words.Where(w => w != "here" && !w.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            .Select(Number).ToList();
        if (numbers.Any(n => n is null) || numbers.Count != (here ? 3 : 6))
        {
            Console.WriteLine(Usage);
            return 1;
        }

        Position from;
        var dangers = new List<AirDanger>();
        var mobsSeen = new List<NpcInfo>();
        if (here)
        {
            using var game = Program.OpenClient(args);
            gameDir ??= Path.GetDirectoryName(game.MainModulePath)!;
            var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
            var world = new WorldReader(game, roots, profile.Data, _ => null).Read();
            from = world.Host.Position;
            mobsSeen.AddRange(world.Mobs.Where(m => !m.IsDead));
            if (mobs is { } margin)
                dangers.AddRange(AirDanger.FromMobs(world.Mobs, margin));
            Console.WriteLine($"Перс: {Fmt(from)}{(world.Host.Flying == true ? ", в полёте" : "")}; мобов рядом {mobsSeen.Count}, агр облетаем: {dangers.Count}");
        }
        else
        {
            from = new Position(numbers[0]!.Value, numbers[2]!.Value, numbers[1]!.Value);
        }

        var n0 = here ? 0 : 3;
        var to = new Position(numbers[n0]!.Value, numbers[n0 + 2]!.Value, numbers[n0 + 1]!.Value);
        gameDir ??= Environment.GetEnvironmentVariable("NOTES_" + profile.Name.Replace(".", "").Replace(" ", "").ToUpperInvariant() + "_DIR");
        if (string.IsNullOrEmpty(gameDir))
        {
            Console.WriteLine("❌ не знаю папку игры: --game <папка element> или запустить клиент и «here»");
            return 2;
        }

        var timer = Stopwatch.StartNew();
        if (AirMap.Open(gameDir!, GuidePoints.MainWorld, profile.Data.GameFiles.Pck, out var problem, Console.WriteLine) is not { } map)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }

        var flat = (float)Math.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Y - from.Y) * (to.Y - from.Y));
        var margin2 = Math.Max(40, Math.Min(400, flat * 0.4f)) + 10;
        var (minX, minY) = (Math.Min(from.X, to.X) - margin2, Math.Min(from.Y, to.Y) - margin2);
        var (maxX, maxY) = (Math.Max(from.X, to.X) + margin2, Math.Max(from.Y, to.Y) + margin2);
        var space = map.Space(minX, minY, maxX, maxY);
        Console.WriteLine($"Сцена прочитана за {timer.ElapsedMilliseconds} мс: тел {space.Brushes.Count}, земля под началом "
                          + $"{Fmt(space.Ground(from.X, from.Y))}, под целью {Fmt(space.Ground(to.X, to.Y))}");

        timer.Restart();
        var finder = new AirPathFinder(space, new AirPathOptions { Dangers = dangers, ClimbCost = climb });
        var path = finder.Find(from, to);
        var direct = AirPathResult.Distance(from, to);
        if (path.Found)
        {
            Console.WriteLine($"✅ путь за {timer.ElapsedMilliseconds} мс: отрезков {path.Points.Count - 1}, {path.Length:0} м "
                              + $"(прямо {direct:0} м), набор высоты {path.Climb:0} м, клеток {path.Explored}, шаг сетки {path.Cell:0.#} м");
            foreach (var p in path.Points)
                Console.WriteLine($"   {Fmt(p)}  земля {Fmt(space.Ground(p.X, p.Y))}");
        }
        else
        {
            Console.WriteLine($"❌ пути нет за {timer.ElapsedMilliseconds} мс: {path.Problem}");
        }

        File.WriteAllText(file, Html(space, minX, minY, maxX, maxY, from, to, path, dangers, mobsSeen), new UTF8Encoding(false));
        Console.WriteLine($"Картинка: {Path.GetFullPath(file)}");
        return path.Found ? 0 : 3;
    }

    private static float? Number(string s)
        => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

    private static string Fmt(Position p) => $"({p.X:0.0}; {p.Y:0.0}; h {p.Height:0.0})";
    private static string Fmt(float? h) => h is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) : "?";

    // Сцена для просмотрщика: three.js, оси — x восток, y вверх (высота), z = −y мира (север от зрителя)
    private static string Html(AirSpace space, float minX, float minY, float maxX, float maxY, Position from, Position to,
        AirPathResult path, IReadOnlyList<AirDanger> dangers, IReadOnlyList<NpcInfo> mobs)
    {
        var ci = CultureInfo.InvariantCulture;
        string F(float v) => v.ToString("0.##", ci);
        string P(Position p) => $"[{F(p.X)},{F(p.Height)},{F(p.Y)}]";

        var step = Math.Max(2f, Math.Max(maxX - minX, maxY - minY) / 250);
        var nx = (int)Math.Ceiling((maxX - minX) / step) + 1;
        var ny = (int)Math.Ceiling((maxY - minY) / step) + 1;
        var ground = new StringBuilder();
        for (var j = 0; j < ny; j++)
            for (var i = 0; i < nx; i++)
            {
                if (ground.Length > 0)
                    ground.Append(',');
                ground.Append(space.Ground(minX + i * step, minY + j * step) is { } g ? F(g) : "null");
            }

        var brushes = string.Join(",", space.Brushes.Select(b => "[" + string.Join(",", Corners(b).Select(c => $"{F(c.X)},{F(c.H)},{F(c.Y)}")) + "]"));
        var json = new StringBuilder();
        json.Append('{');
        json.Append($"\"minX\":{F(minX)},\"minY\":{F(minY)},\"step\":{F(step)},\"nx\":{nx},\"ny\":{ny},\"ground\":[{ground}],");
        json.Append($"\"brushes\":[{brushes}],");
        json.Append($"\"from\":{P(from)},\"to\":{P(to)},");
        json.Append($"\"path\":[{string.Join(",", path.Points.Select(P))}],\"found\":{(path.Found ? "true" : "false")},");
        json.Append($"\"dangers\":[{string.Join(",", dangers.Select(d => $"[{F(d.Center.X)},{F(d.Center.Height)},{F(d.Center.Y)},{F(d.Radius)}]"))}],");
        json.Append($"\"mobs\":[{string.Join(",", mobs.Select(m => P(m.Position)))}],");
        var info = path.Found
            ? $"путь {path.Length:0} м (прямо {AirPathResult.Distance(from, to):0} м), отрезков {path.Points.Count - 1}, набор высоты {path.Climb:0} м"
            : $"пути нет: {path.Problem}";
        json.Append($"\"info\":\"{info.Replace("\"", "'")}\"");
        json.Append('}');
        return ViewerTemplate.Replace("/*DATA*/null", json.ToString());
    }

    // Вершины выпуклого тела: пересечения троек плоскостей, лежащие внутри (с допуском)
    private static IEnumerable<(float X, float H, float Y)> Corners(ConvexBrush b)
    {
        var planes = b.Planes;
        var result = new List<(float, float, float)>();
        for (var i = 0; i < planes.Count; i++)
            for (var j = i + 1; j < planes.Count; j++)
                for (var k = j + 1; k < planes.Count; k++)
                {
                    if (Solve(planes[i], planes[j], planes[k]) is not { } p)
                        continue;
                    if (b.Contains(p.X, p.H, p.Y, 0.05f))
                        result.Add(p);
                }
        // Плоскостей нет (тело — только коробка) — углы коробки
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

    private const string ViewerTemplate = """
<!doctype html>
<html lang="ru"><head><meta charset="utf-8"><title>Полёт бота</title>
<style>
 html,body{margin:0;height:100%;background:#1b1f24;color:#dde;font:13px system-ui,sans-serif;overflow:hidden}
 #info{position:absolute;left:12px;top:10px;background:#000a;padding:8px 10px;border-radius:6px;max-width:60ch;line-height:1.5}
 .k{display:inline-block;width:10px;height:10px;border-radius:2px;margin-right:4px;vertical-align:-1px}
</style>
<script type="importmap">{"imports":{"three":"https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js","three/addons/":"https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/"}}</script>
</head><body><div id="info"></div>
<script type="module">
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { ConvexGeometry } from 'three/addons/geometries/ConvexGeometry.js';
const D = /*DATA*/null;
// Мир (x, высота, y) → сцена (x, y вверх, −y): север от зрителя, восток вправо
const V = (x, h, y) => new THREE.Vector3(x, h, -y);
document.getElementById('info').innerHTML =
  `<b>${D.info}</b><br>` +
  `<span class="k" style="background:#3ddc84"></span>откуда <span class="k" style="background:#ff5252"></span>куда ` +
  `<span class="k" style="background:#ffd54f"></span>путь <span class="k" style="background:#888"></span>прямая ` +
  `<span class="k" style="background:#c77dff"></span>камни, дома, деревья <span class="k" style="background:#ff7043"></span>агр мобов<br>` +
  `Мышь: левая — крутить, правая — сдвиг, колесо — ближе. Север — от вас.`;
const scene = new THREE.Scene();
scene.background = new THREE.Color(0x1b1f24);
const camera = new THREE.PerspectiveCamera(55, innerWidth / innerHeight, 0.5, 20000);
const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setSize(innerWidth, innerHeight); renderer.setPixelRatio(devicePixelRatio);
document.body.appendChild(renderer.domElement);
scene.add(new THREE.HemisphereLight(0xffffff, 0x334455, 1.6));
const sun = new THREE.DirectionalLight(0xffffff, 1.2); sun.position.set(300, 500, 200); scene.add(sun);

// Земля: сетка высот, цвет по высоте
let lo = Infinity, hi = -Infinity;
for (const g of D.ground) if (g !== null) { lo = Math.min(lo, g); hi = Math.max(hi, g); }
const geo = new THREE.BufferGeometry(), pos = [], col = [], idx = [];
for (let j = 0; j < D.ny; j++) for (let i = 0; i < D.nx; i++) {
  const g = D.ground[j * D.nx + i] ?? lo;
  const p = V(D.minX + i * D.step, g, D.minY + j * D.step); pos.push(p.x, p.y, p.z);
  const t = (g - lo) / Math.max(1, hi - lo);
  const c = new THREE.Color().setHSL(0.33 - 0.25 * t, 0.45, 0.22 + 0.45 * t); col.push(c.r, c.g, c.b);
}
for (let j = 0; j < D.ny - 1; j++) for (let i = 0; i < D.nx - 1; i++) {
  const a = j * D.nx + i, b = a + 1, c = a + D.nx, d = c + 1; idx.push(a, c, b, b, c, d);
}
geo.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
geo.setAttribute('color', new THREE.Float32BufferAttribute(col, 3));
geo.setIndex(idx); geo.computeVertexNormals();
scene.add(new THREE.Mesh(geo, new THREE.MeshLambertMaterial({ vertexColors: true, side: THREE.DoubleSide })));
const wire = new THREE.LineSegments(new THREE.WireframeGeometry(geo), new THREE.LineBasicMaterial({ color: 0x000000, transparent: true, opacity: 0.08 }));
scene.add(wire);

// Тела
const bodyMat = new THREE.MeshLambertMaterial({ color: 0xc77dff, transparent: true, opacity: 0.75 });
for (const b of D.brushes) {
  const pts = []; for (let k = 0; k < b.length; k += 3) pts.push(V(b[k], b[k + 1], b[k + 2]));
  try { scene.add(new THREE.Mesh(new ConvexGeometry(pts), bodyMat)); } catch (e) { }
}

// Шары агра и мобы
for (const [x, h, y, r] of D.dangers) {
  const m = new THREE.Mesh(new THREE.SphereGeometry(r, 24, 16), new THREE.MeshLambertMaterial({ color: 0xff7043, transparent: true, opacity: 0.22, depthWrite: false }));
  m.position.copy(V(x, h, y)); scene.add(m);
}
for (const [x, h, y] of D.mobs) {
  const m = new THREE.Mesh(new THREE.ConeGeometry(0.8, 2.5, 8), new THREE.MeshLambertMaterial({ color: 0xff7043 }));
  m.position.copy(V(x, h + 1.25, y)); scene.add(m);
}

// Начало, цель, прямая и путь
const ball = (p, c) => { const m = new THREE.Mesh(new THREE.SphereGeometry(1.5, 16, 12), new THREE.MeshBasicMaterial({ color: c })); m.position.copy(V(...p)); scene.add(m); };
ball(D.from, 0x3ddc84); ball(D.to, 0xff5252);
const line = (pts, c, dashed) => {
  const g = new THREE.BufferGeometry().setFromPoints(pts.map(p => V(...p)));
  const m = dashed ? new THREE.LineDashedMaterial({ color: c, dashSize: 3, gapSize: 2 }) : new THREE.LineBasicMaterial({ color: c });
  const l = new THREE.Line(g, m); if (dashed) l.computeLineDistances(); scene.add(l);
};
line([D.from, D.to], 0x888888, true);
if (D.path.length > 1) {
  const curve = new THREE.CatmullRomCurve3(D.path.map(p => V(...p)), false, 'catmullrom', 0);
  scene.add(new THREE.Mesh(new THREE.TubeGeometry(curve, D.path.length * 40, 0.6, 8, false), new THREE.MeshBasicMaterial({ color: 0xffd54f })));
  for (const p of D.path.slice(1, -1)) ball(p, 0xffd54f);
  // Тени пути на землю — видно, где он над рельефом
  for (const p of D.path) {
    const k = Math.round((p[0] - D.minX) / D.step) + Math.round((p[2] - D.minY) / D.step) * D.nx;
    const g = D.ground[k]; if (g !== null && g !== undefined) line([p, [p[0], g, p[2]]], 0xffd54f, true);
  }
}

const mid = V((D.from[0] + D.to[0]) / 2, (D.from[1] + D.to[1]) / 2, (D.from[2] + D.to[2]) / 2);
const span = Math.max(60, Math.hypot(D.to[0] - D.from[0], D.to[2] - D.from[2]));
camera.position.set(mid.x - span * 0.3, mid.y + span * 0.6, mid.z + span * 0.9);
const controls = new OrbitControls(camera, renderer.domElement);
controls.target.copy(mid); controls.update();
addEventListener('resize', () => { camera.aspect = innerWidth / innerHeight; camera.updateProjectionMatrix(); renderer.setSize(innerWidth, innerHeight); });
renderer.setAnimationLoop(() => { controls.update(); renderer.render(scene, camera); });
</script></body></html>
""";
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using Notes.Core.Travel;

namespace Notes.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // До первого обращения к типам из вшитых dll
        EmbeddedAssemblies.Register();
        if (args.Length > 0 && args[0] == "--navmesh")
            return BuildNavMesh(args.Skip(1).ToList());
        Run();
        return 0;
    }

    // Отдельный метод: JIT компилирует его уже после регистрации загрузчика
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run()
    {
        // Копий из одной папки — сколько угодно: настройки у каждого персонажа свои (characters\<сервер>\Ник.json), а один
        // клиент двумя окнами не занять (ClientLock)
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    /// <summary>
    /// Строитель навсетки — тот же exe без окна: <c>Notes.exe --navmesh &lt;профиль&gt; &lt;папка element&gt; &lt;карта&gt;
    /// &lt;квадрат | -&gt; [--near X Y] [--store папка] [--threads N] [--cell м] [--radius м] [--band м]</c> (квадрат «-» — квадрат
    /// точки --near). Строит квадрат в склад и выходит; ход — в стандартный вывод, итог — кодом выхода (<see cref="NavBuildJob"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int BuildNavMesh(List<string> args)
    {
        // Окна нет: вывод — только если запустивший его перенаправил
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        // Постройка — минуты на всех ядрах: игра и боты важнее
        using (var self = Process.GetCurrentProcess())
            self.PriorityClass = ProcessPriorityClass.BelowNormal;

        var job = new NavBuildJob();
        var words = new List<string>();
        var wrong = NavBuildJob.ParseOptions(args, ref job, words);
        if (wrong is not null || words.Count != 4)
        {
            output.WriteLine(wrong ?? "Notes.exe --navmesh <профиль> <папка element> <карта> <квадрат | -> [--near X Y] [--store папка] [--threads N]");
            return NavBuildJob.BadArguments;
        }
        int? quad = int.TryParse(words[3], out var q) ? q : null;
        if (quad is null && job.NearX is null)
        {
            output.WriteLine("Квадрат «-» — только с --near X Y");
            return NavBuildJob.BadArguments;
        }
        job = job with { Server = words[0], GameDirectory = words[1], Map = words[2], Quad = quad };
        try
        {
            return job.Run(output.WriteLine);
        }
        catch (Exception e)
        {
            output.WriteLine($"❌ {e}");
            return NavBuildJob.Failed;
        }
    }
}

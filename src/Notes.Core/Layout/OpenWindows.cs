using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Notes.Core.Clients;

namespace Notes.Core.Layout;

/// <summary>Открытое окно программы: окно, PID, программа (имя exe), название.</summary>
public sealed record OpenWindow(IntPtr Window, int Pid, string Process, string Title)
{
    /// <summary>Как показать в списке выбора.</summary>
    public string Display => $"{Title} ({Process})";
}

/// <summary>Добавленное вручную окно и какое открытое ему нашлось (null — сейчас не открыто).</summary>
public sealed record ExtraMatch(ExtraWindow Wanted, OpenWindow? Found);

/// <summary>
/// Окна других программ для «Окна игр»: те же, что в Alt+Tab (видимые, без владельца, с названием, не служебные), кроме
/// клиентов PW (их панель берёт сама) и окон самого бота.
/// </summary>
public static class OpenWindows
{
    // Имена программ по PID: спрашивать систему дважды в секунду про каждое окно незачем
    private static readonly Dictionary<int, string> Names = new();

    public static List<OpenWindow> List()
    {
        var own = System.Diagnostics.Process.GetCurrentProcess().Id;
        var windows = new List<OpenWindow>();
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || GetWindow(window, GwOwner) != IntPtr.Zero
                || (GetWindowLong(window, GwlExStyle) & WsExToolWindow) != 0 || IsCloaked(window))
                return true;
            GetWindowThreadProcessId(window, out var pid);
            var title = NativeWindows.GetTitle(window);
            if (pid == own || title.Trim().Length == 0 || NativeWindows.IsClientWindowClass(ClassName(window)))
                return true;
            windows.Add(new OpenWindow(window, pid, ProcessName(pid), title));
            return true;
        }, IntPtr.Zero);

        lock (Names)
        {
            foreach (var gone in Names.Keys.Where(pid => windows.All(w => w.Pid != pid)).ToList())
                Names.Remove(gone);
        }
        return windows;
    }

    /// <summary>Окна клиентов PW (их в <see cref="List"/> нет): выбрать исключение.</summary>
    public static List<OpenWindow> Clients()
        => NativeWindows.FindClientWindows()
            .Select(w => new OpenWindow(w.Window, w.Pid, ProcessName(w.Pid), NativeWindows.GetTitle(w.Window)))
            .ToList();

    /// <summary>Процесс с этим PID жив и это та же программа (PID закрытого процесса Windows отдаёт новым).</summary>
    public static bool IsRunning(int pid, string process)
    {
        try
        {
            using var running = System.Diagnostics.Process.GetProcessById(pid);
            return !running.HasExited && string.Equals(running.ProcessName + ".exe", process, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Найти добавленные окна среди открытых: сначала та же программа и то же название, потом — любое ещё не взятое окно этой
    /// программы. Одно окно — одному добавленному.
    /// </summary>
    public static List<ExtraMatch> Match(IReadOnlyList<ExtraWindow> wanted, IReadOnlyList<OpenWindow> open)
    {
        var found = new OpenWindow?[wanted.Count];
        var taken = new HashSet<IntPtr>();
        for (var i = 0; i < wanted.Count; i++)
        {
            found[i] = open.FirstOrDefault(w => SameProcess(w, wanted[i]) && w.Title == wanted[i].Title && !taken.Contains(w.Window));
            if (found[i] is { } w)
                taken.Add(w.Window);
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (found[i] is not null)
                continue;
            found[i] = open.FirstOrDefault(w => SameProcess(w, wanted[i]) && !taken.Contains(w.Window));
            if (found[i] is { } w)
                taken.Add(w.Window);
        }

        return wanted.Select((e, i) => new ExtraMatch(e, found[i])).ToList();
    }

    private static bool SameProcess(OpenWindow window, ExtraWindow wanted)
        => string.Equals(window.Process, wanted.Process, StringComparison.OrdinalIgnoreCase);

    private static string ProcessName(int pid)
    {
        lock (Names)
        {
            if (Names.TryGetValue(pid, out var known))
                return known;
        }

        string name;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            name = process.ProcessName + ".exe";
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            name = "PID " + pid;
        }

        lock (Names)
            Names[pid] = name;
        return name;
    }

    // Окна приложений Windows (Параметры, Калькулятор), которые «открыты», но не показаны: в Alt+Tab их нет
    private static bool IsCloaked(IntPtr window)
        => DwmGetWindowAttribute(window, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static string ClassName(IntPtr window)
    {
        var name = new StringBuilder(256);
        return GetClassName(window, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    private const uint GwOwner = 4;
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x80;
    private const int DwmwaCloaked = 14;

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int maxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}

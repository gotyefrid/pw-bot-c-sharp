using System;
using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.Layout;

/// <summary>Исключение и открыт ли сейчас его клиент — для окна настроек.</summary>
public sealed record ExcludedMatch(ExcludedWindow Wanted, bool Open);

/// <summary>Открытый клиент PW в списке «Исключить окно…»: ник или заголовок и PID (у клиентов без бота заголовки одинаковые).</summary>
public sealed record ClientChoice(OpenWindow Window)
{
    public string Display => $"{LayoutGeometry.Caption(Window.Title, Window.Pid)} · PID {Window.Pid}";
}

/// <summary>
/// Окна-исключения «Окна игр»: клиенты PW, которые модуль не двигает и не показывает на панели. Заголовок прописал бот
/// («ник PID») — исключение по нику, держится и после перезапуска клиента. Клиент запущен без бота (у всех одно
/// название) — по PID, пока этот клиент открыт.
/// </summary>
public static class Exclusions
{
    /// <summary>Исключение для этого клиента: по нику, если заголовок прописал бот, иначе по PID.</summary>
    public static ExcludedWindow For(OpenWindow client)
        => HasNick(client.Title, client.Pid)
            ? new ExcludedWindow { Process = client.Process, Title = LayoutGeometry.Caption(client.Title, client.Pid) }
            : new ExcludedWindow { Process = client.Process, Title = client.Title.Trim(), Pid = client.Pid };

    /// <summary>Клиент исключён: тот же PID или (у исключения по нику) тот же ник в заголовке.</summary>
    public static bool Contains(IEnumerable<ExcludedWindow> excluded, string title, int pid)
        => excluded.Any(e => e.Pid != 0
            ? e.Pid == pid
            : HasNick(title, pid) && LayoutGeometry.Caption(title, pid) == e.Title);

    /// <summary>Без исключений по PID, чей клиент закрыт: PID закрытого процесса Windows отдаст другому.</summary>
    public static List<ExcludedWindow> WithoutClosed(IEnumerable<ExcludedWindow> excluded, Func<ExcludedWindow, bool> isRunning)
        => excluded.Where(e => e.Pid == 0 || isRunning(e)).ToList();

    // Заголовок прописал бот: «ник PID»
    private static bool HasNick(string title, int pid)
    {
        var text = title.Trim();
        var suffix = " " + pid;
        return text.EndsWith(suffix, StringComparison.Ordinal) && text.Substring(0, text.Length - suffix.Length).Trim().Length > 0;
    }
}

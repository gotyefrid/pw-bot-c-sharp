using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Clients;

/// <summary>Запущенный клиент игры.</summary>
public sealed record GameClient(int Pid, string? Nick, IntPtr Window, string? ExePath)
{
    /// <summary>Как показать в списке выбора.</summary>
    public string Display => Nick is null ? $"PID {Pid} — персонаж не в мире" : $"{Nick} (PID {Pid})";

    /// <summary>Заголовок окна игры: «Ник PID», без ника — просто PID (как в старом боте).</summary>
    public string WindowTitle => WindowTitles.For(Nick, Pid);
}

public static class WindowTitles
{
    public static string For(string? nick, int pid) => $"{nick} {pid}".Trim();
}

/// <summary>Процесс клиента игры, как его видит система: PID, главное окно, путь exe (null — не достать: права).</summary>
public sealed record ClientProcess(int Pid, IntPtr Window, string? ExePath);

/// <summary>Откуда берутся процессы и ники. Подменяется в тестах.</summary>
public interface IClientSource
{
    /// <summary>Все запущенные клиенты игры.</summary>
    IReadOnlyList<ClientProcess> FindProcesses();

    /// <summary>Ник персонажа в клиенте или null (экран выбора, нет доступа).</summary>
    string? ReadNick(int pid);
}

public static class ClientList
{
    /// <summary>Клиенты по возрастанию PID — порядок не прыгает при обновлении списка.</summary>
    public static List<GameClient> Build(IClientSource source) => Build(source, source.FindProcesses(), null);

    /// <summary>
    /// Клиенты «Игры» (<see cref="IsOfGame"/>) по возрастанию PID; ники остальных не читаются. «Игра» не задана — все.
    /// </summary>
    public static List<GameClient> Build(IClientSource source, IReadOnlyList<ClientProcess> processes, string? game)
        => processes
            .Where(p => IsOfGame(p.ExePath, game))
            .OrderBy(p => p.Pid)
            .Select(p => new GameClient(p.Pid, source.ReadNick(p.Pid), p.Window, p.ExePath))
            .ToList();

    /// <summary>
    /// Клиент запущен из exe «Игры»; «Игра» не задана — подходит любой. Путь не прочитан (права) — не подходит:
    /// не проверить, что это та игра.
    /// </summary>
    public static bool IsOfGame(string? exePath, string? game)
        => game is null || string.Equals(exePath, game, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// «Игра», которую можно взять у запущенных клиентов без вопроса: у всех клиентов сервера (ник читается этим
    /// профилем) один и тот же exe. Exe разные или путь не прочитан — не угадываем: «Игрой» станет exe клиента,
    /// к которому подключатся.
    /// </summary>
    public static string? GuessGame(IEnumerable<GameClient> clients)
    {
        var paths = clients.Where(c => c.Nick is not null).Select(c => c.ExePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return paths.Count == 1 ? paths[0] : null;
    }

    /// <summary>
    /// Кого выбрать после обновления списка: того же по PID, если он ещё жив — обновление списка и переименование окон
    /// не подменяют подключённый клиент. Иначе (запуск бота, клиент закрылся) — из свободных (не занятых другим окном бота):
    /// клиент последнего персонажа, потом первый, у кого читается ник (ник читается, только если профиль сервера подходит
    /// к клиенту), потом первый свободный.
    /// </summary>
    public static GameClient? KeepSelection(IReadOnlyList<GameClient> clients, int? selectedPid, string? lastNick = null, Func<int, bool>? isTaken = null)
    {
        if (clients.FirstOrDefault(c => c.Pid == selectedPid) is { } same)
            return same;

        var free = clients.Where(c => isTaken?.Invoke(c.Pid) != true).ToList();
        return free.FirstOrDefault(c => !string.IsNullOrEmpty(lastNick) && c.Nick == lastNick)
            ?? free.FirstOrDefault(c => c.Nick is not null)
            ?? free.FirstOrDefault()
            ?? clients.FirstOrDefault();
    }
}

/// <summary>Настоящие процессы и память. Ник читается отдельным дескриптором только на чтение.</summary>
public sealed class SystemClientSource(ProfileData profile) : IClientSource
{
    public IReadOnlyList<ClientProcess> FindProcesses() => Running();

    /// <summary>
    /// Клиенты, запущенные прямо сейчас, — свежий опрос системы (ники не читаются, профиль не нужен).
    /// Клиент — процесс с окном игры, имя exe не важно: у Comeback есть ElementClient.exe и ElementClient_test.exe,
    /// игроки запускают любой; у PW Classic — client.exe (старый elementclient.exe бот не поддерживает).
    /// </summary>
    public static IReadOnlyList<ClientProcess> Running()
        => NativeWindows.FindClientProcesses()
            .Select(pid => new ClientProcess(pid, NativeWindows.FindMainWindow(pid), MainModulePath(pid)))
            .ToList();

    /// <summary>Путь exe процесса; null — процесс закрылся или пути не достать (права).</summary>
    private static string? MainModulePath(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName;
        }
        catch (Exception e) when (e is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    public string? ReadNick(int pid)
    {
        try
        {
            using var game = GameProcess.Open(pid);
            var name = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile), profile).TryReadHostName();
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }
}

/// <summary>
/// Ники клиентов на время запуска окна: первая вкладка их читает (каждый — поиск адресов в памяти клиента), остальные вкладки
/// того же сервера берут готовые. Процессы — каждый раз свежие, непрочитанный ник не запоминается: клиент, который запустили,
/// закрыли или в который вошли, пока окно запускается, не теряется.
/// </summary>
public sealed class StartNicks
{
    private readonly Dictionary<(string Server, int Pid), string> _nicks = new();

    /// <summary>Источник для вкладки сервера <paramref name="server"/> поверх <paramref name="source"/>.</summary>
    public IClientSource For(string server, IClientSource source) => new Source(_nicks, server, source);

    private sealed class Source(Dictionary<(string Server, int Pid), string> nicks, string server, IClientSource source) : IClientSource
    {
        public IReadOnlyList<ClientProcess> FindProcesses() => source.FindProcesses();

        public string? ReadNick(int pid)
        {
            if (nicks.TryGetValue((server, pid), out var known))
                return known;
            if (source.ReadNick(pid) is not { } nick)
                return null;
            return nicks[(server, pid)] = nick;
        }
    }
}

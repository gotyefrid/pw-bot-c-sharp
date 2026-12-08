using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Notes.Core.Clients;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Notes.Core.Control;

/// <summary>
/// Канал управления окном бота извне (мост MCP — tools/Notes.Mcp): именованный канал Windows, имя — отпечаток PID окна
/// (<see cref="MutexNames"/>), так что по имени не понять, чей он. Один запрос — одна строка JSON, ответ — одна строка JSON:
/// <c>{"command":"status"}</c> → <c>{"ok":true,"result":…}</c> или <c>{"ok":false,"error":"…"}</c>.
/// </summary>
public static class ControlPipe
{
    /// <summary>Имя канала окна с этим PID (без <c>\\.\pipe\</c>).</summary>
    public static string NameFor(int pid) => MutexNames.Fingerprint("control", pid.ToString());

    /// <summary>PID окон бота, у которых сейчас открыт канал.</summary>
    public static IReadOnlyList<int> Running()
    {
        var pipes = new HashSet<string>(PipeNames(), StringComparer.OrdinalIgnoreCase);
        var found = new List<int>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (pipes.Contains(NameFor(process.Id)))
                    found.Add(process.Id);
            }
        }
        found.Sort();
        return found;
    }

    /// <summary>
    /// Запрос окну с этим PID; ответ — как прислало окно. Не ответило за <paramref name="timeout"/> — <see cref="TimeoutException"/>,
    /// канала нет или оборвался — <see cref="IOException"/>.
    /// </summary>
    public static JObject Send(int pid, JObject request, TimeSpan timeout)
    {
        using var pipe = new NamedPipeClientStream(".", NameFor(pid), PipeDirection.InOut);
        pipe.Connect((int)timeout.TotalMilliseconds);
        using var writer = new StreamWriter(pipe, Utf8, 4096, leaveOpen: true) { NewLine = "\n" };
        writer.WriteLine(request.ToString(Formatting.None));
        writer.Flush();
        using var reader = new StreamReader(pipe, Utf8, false, 4096, leaveOpen: true);
        var reading = reader.ReadLineAsync();
        if (!reading.Wait(timeout))
            throw new TimeoutException($"Окно бота не ответило за {timeout.TotalSeconds:0} с");
        var line = reading.Result ?? throw new IOException("Окно бота закрыло канал, не ответив");
        return JObject.Parse(line);
    }

    internal static readonly Encoding Utf8 = new UTF8Encoding(false);

    // Имена всех открытых каналов: перечисление \\.\pipe\ (открыть канал, чтобы проверить, — значит занять его)
    private static IEnumerable<string> PipeNames()
    {
        var handle = FindFirstFile(@"\\.\pipe\*", out var data);
        if (handle == InvalidHandle)
            yield break;
        try
        {
            do
                yield return data.FileName;
            while (FindNextFile(handle, out data));
        }
        finally
        {
            FindClose(handle);
        }
    }

    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string AlternateName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFile(string name, out FindData data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextFile(IntPtr handle, out FindData data);

    [DllImport("kernel32.dll")]
    private static extern bool FindClose(IntPtr handle);
}

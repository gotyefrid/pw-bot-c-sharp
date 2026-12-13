using System;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Notes.Core.Resources;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Файловое состояние автояшмы: <c>%AppData%\Notes\jade\&lt;сервер&gt;\&lt;roleId&gt;.json</c>.
/// Хранятся только отметки дня и сдачи/награды; план и отклонённые коты на диск не попадают —
/// они заново строятся по котобазе и рынку. Запись атомарная (временный файл и подмена),
/// чтение и запись — с <see cref="FileShare.ReadWrite"/>, испорченный файл становится <c>.bad</c>.
/// </summary>
public sealed class JsonJadeStateStore : IJadeStateStore
{
    public const string FolderName = "jade";

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerSettings Json = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore,
        Formatting = Formatting.Indented,
    };

    private readonly string _directory;

    /// <param name="serverId">Id профиля сервера (<see cref="Profiles.ProfileData.Id"/>), например pwclassic136.</param>
    /// <param name="root">Корень хранилища (для тестов); null — <see cref="DefaultRoot"/>.</param>
    public JsonJadeStateStore(string serverId, string? root = null)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            throw new ArgumentException("Не задан сервер состояния автояшмы", nameof(serverId));

        _directory = Path.Combine(root ?? DefaultRoot, SafeName(serverId));
    }

    /// <summary>Корень по умолчанию: %AppData%\Notes\jade.</summary>
    public static string DefaultRoot
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            SharedFolder.Name, FolderName);

    /// <summary>Почему последняя запись/чтение не удались; null — всё хорошо.</summary>
    public string? LastProblem { get; private set; }

    /// <summary>Файл состояния роли. RoleID — уже без служебных старших битов WID.</summary>
    internal string PathFor(uint roleId)
        => Path.Combine(_directory, roleId.ToString(CultureInfo.InvariantCulture) + ".json");

    public JadeMemoryState Load(uint roleId, ulong dayKey)
    {
        string today = InMemoryJadeStateStore.DayText(dayKey);
        var memory = new JadeMemoryState();
        FileState? file = Read(roleId);
        if (file is not null)
        {
            memory.DayKey = file.DayKey ?? "";
            memory.CompletedDayKey = file.CompletedDayKey ?? "";
            memory.DeliveredDayKey = file.DeliveredDayKey ?? "";
            memory.DeliveredAtUnix = file.DeliveredAtUnix;
            memory.RewardExpected = file.RewardExpected;
            memory.RewardClaimedToday = file.RewardClaimedToday;
            memory.AcceptedProvisional = file.AcceptedProvisional;
            memory.DeliveryPending = file.DeliveryPending;
            memory.DeliveryBagBefore = file.DeliveryBagBefore;
        }

        if (string.IsNullOrEmpty(memory.DayKey))
            memory.DayKey = today;
        else if (memory.DayKey != today)
            InMemoryJadeStateStore.StartNewDay(memory, dayKey);

        return memory;
    }

    public void Save(uint roleId, JadeMemoryState memory)
    {
        var file = new FileState
        {
            DayKey = memory.DayKey,
            CompletedDayKey = memory.CompletedDayKey,
            DeliveredDayKey = memory.DeliveredDayKey,
            DeliveredAtUnix = memory.DeliveredAtUnix,
            RewardExpected = memory.RewardExpected,
            RewardClaimedToday = memory.RewardClaimedToday,
            AcceptedProvisional = memory.AcceptedProvisional,
            DeliveryPending = memory.DeliveryPending,
            DeliveryBagBefore = memory.DeliveryBagBefore,
        };

        try
        {
            Write(PathFor(roleId), JsonConvert.SerializeObject(file, Json));
            LastProblem = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Диск занят/только для чтения: бот продолжает работу, состояние остаётся в памяти.
            LastProblem = $"Состояние автояшмы не сохранено: {e.Message}";
        }
    }

    public void Remove(uint roleId)
    {
        string path = PathFor(roleId);
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            LastProblem = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LastProblem = $"Состояние автояшмы не удалено: {e.Message}";
        }
    }

    private FileState? Read(uint roleId)
    {
        string path = PathFor(roleId);
        if (!File.Exists(path))
            return null;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            FileState? state = JsonConvert.DeserializeObject<FileState>(reader.ReadToEnd(), Json);
            if (state is null)
                throw new JsonSerializationException("пустое состояние");

            LastProblem = null;
            return state;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            CopyBad(path);
            LastProblem = $"Состояние автояшмы испорчено, начинаю день заново: {e.Message}";
            return null;
        }
    }

    private static void Write(string path, string text)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string temp = path + "." + System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + "." +
                      Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
            using (var writer = new StreamWriter(stream, Utf8))
            {
                writer.Write(text);
            }

            if (File.Exists(path))
                File.Replace(temp, path, destinationBackupFileName: null);
            else
                File.Move(temp, path);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void CopyBad(string path)
    {
        try
        {
            File.Copy(path, path + ".bad", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Копию не сделать (файл держат) — главное, что чтение не упало.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Временный файл уберёт следующая запись.
        }
    }

    private static string SafeName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var safe = new StringBuilder(name.Length);
        foreach (char value in name)
            safe.Append(Array.IndexOf(invalid, value) >= 0 ? '_' : value);
        return safe.ToString();
    }

    /// <summary>Поля, которые переживают перезапуск. План и TTL-отклонения сюда не входят.</summary>
    private sealed class FileState
    {
        public string? DayKey { get; set; }
        public string? CompletedDayKey { get; set; }
        public string? DeliveredDayKey { get; set; }
        public long DeliveredAtUnix { get; set; }
        public bool RewardExpected { get; set; }
        public bool RewardClaimedToday { get; set; }
        public bool AcceptedProvisional { get; set; }
        public bool DeliveryPending { get; set; }
        public uint DeliveryBagBefore { get; set; }
    }
}

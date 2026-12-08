using System;
using System.Collections;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace Notes.Core.Settings;

/// <summary>Путь к настройке неверный или значение не подходит: текст — для того, кто правит.</summary>
public sealed class SettingsPathException(string message) : Exception(message);

/// <summary>
/// Настройки персонажа по пути из имён, как в его файле: <c>loot.waitSeconds</c>, <c>clicker.steps.0</c> (номер в списке — с 0).
/// Правка — на месте, в том же объекте (окно и бот узнают о ней как о правке в окне). Подключение, лог окна и Telegram сюда не
/// входят: они общие у окна, а в Telegram — токен.
/// </summary>
public static class SettingsPath
{
    private static readonly string[] WindowOwn = ["connection", "logView", "chatNotify"];

    /// <summary>Настройки (или их часть по <paramref name="path"/>) — JSON, как в файле.</summary>
    public static JToken Read(BotSettings settings, string? path)
    {
        var all = JObject.Parse(SettingsJson.Serialize(settings));
        foreach (var name in WindowOwn)
            all.Remove(name);
        if (string.IsNullOrWhiteSpace(path))
            return all;

        JToken current = all;
        foreach (var name in Split(path!))
        {
            current = current switch
            {
                JObject o => o[name],
                JArray a when int.TryParse(name, out var i) && i >= 0 && i < a.Count => a[i],
                _ => null,
            } ?? throw new SettingsPathException($"Нет настройки {path}: нет «{name}»{Known(current)}");
        }
        return current;
    }

    /// <summary>Поставить значение по пути; значение — JSON того же вида, что в файле (число, строка, список, объект).</summary>
    public static void Write(BotSettings settings, string path, JToken value)
    {
        var names = Split(path);
        if (WindowOwn.Contains(names[0]))
            throw new SettingsPathException($"«{names[0]}» — настройки окна, а не персонажа: их здесь не меняют");

        object target = settings;
        foreach (var name in names.Take(names.Length - 1))
            target = Get(target, name, path) ?? throw new SettingsPathException($"Нет настройки {path}: «{name}» пусто");

        var last = names[names.Length - 1];
        if (target is IList list && !list.IsReadOnly)
        {
            var index = Index(list, last, path);
            list[index] = Convert(value, ElementType(list), path);
            return;
        }

        var property = Property(target, last, path);
        if (!property.Writable || property.ValueProvider is null)
            throw new SettingsPathException($"Настройку {path} не меняют");
        property.ValueProvider.SetValue(target, Convert(value, property.PropertyType!, path));
    }

    private static string[] Split(string path)
    {
        var names = path.Split('.').Select(n => n.Trim()).ToArray();
        if (names.Length == 0 || names.Any(n => n.Length == 0))
            throw new SettingsPathException($"Путь «{path}» неверный: имена через точку, например loot.waitSeconds");
        return names;
    }

    private static object? Get(object target, string name, string path)
    {
        if (target is IList list)
            return list[Index(list, name, path)];
        var property = Property(target, name, path);
        return property.ValueProvider!.GetValue(target);
    }

    private static int Index(IList list, string name, string path)
        => int.TryParse(name, out var i) && i >= 0 && i < list.Count
            ? i
            : throw new SettingsPathException($"Нет настройки {path}: в списке {list.Count} шт., номера с 0, а не «{name}»");

    private static JsonProperty Property(object target, string name, string path)
    {
        if (SettingsJson.Serializer.ContractResolver.ResolveContract(target.GetType()) is not JsonObjectContract contract)
            throw new SettingsPathException($"Нет настройки {path}: у «{name}» нет полей");
        return contract.Properties.FirstOrDefault(p => !p.Ignored && p.PropertyName == name)
            ?? throw new SettingsPathException(
                $"Нет настройки {path}: нет «{name}». Есть: {string.Join(", ", contract.Properties.Where(p => !p.Ignored).Select(p => p.PropertyName))}");
    }

    private static Type ElementType(IList list)
        => list.GetType().GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(System.Collections.Generic.IList<>))
            ?.GetGenericArguments()[0] ?? typeof(object);

    private static object? Convert(JToken value, Type type, string path)
    {
        try
        {
            return value.ToObject(type, SettingsJson.Serializer);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            throw new SettingsPathException($"Значение {value.ToString(Formatting.None)} не подходит для {path}: {e.Message}");
        }
    }

    private static string Known(JToken at) => at is JObject o ? $". Есть: {string.Join(", ", o.Properties().Select(p => p.Name))}" : "";
}

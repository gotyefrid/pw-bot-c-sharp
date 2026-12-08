using System.Collections.Generic;
using Notes.Core.Settings;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Notes.Tests.Settings;

/// <summary>Настройки по пути из имён, как в файле: чтение и правка на месте (канал управления окном).</summary>
public class SettingsPathTests
{
    private readonly BotSettings _settings = new();

    [Fact]
    public void Read_whole_without_window_own_parts()
    {
        _settings.ChatNotify.Token = "секрет";

        var all = (JObject)SettingsPath.Read(_settings, null);

        Assert.NotNull(all["walk"]);
        Assert.Null(all["chatNotify"]);
        Assert.Null(all["connection"]);
        Assert.Null(all["logView"]);
        Assert.DoesNotContain("секрет", all.ToString());
    }

    [Fact]
    public void Read_part_by_path()
    {
        _settings.Walk.AggroMargin = 7;

        Assert.Equal(7, (int)SettingsPath.Read(_settings, "walk.aggroMargin"));
    }

    [Fact]
    public void Read_unknown_name_lists_known()
    {
        var e = Assert.Throws<SettingsPathException>(() => SettingsPath.Read(_settings, "walk.nope"));

        Assert.Contains("aggroMargin", e.Message);
    }

    [Fact]
    public void Write_number_in_place_and_reports_edit()
    {
        var walk = _settings.Walk;
        var edited = 0;
        _settings.Edited += () => edited++;

        SettingsPath.Write(_settings, "walk.aggroMargin", 12);

        Assert.Same(walk, _settings.Walk);
        Assert.Equal(12, walk.AggroMargin);
        Assert.Equal(1, edited);
    }

    [Fact]
    public void Write_bool_float_and_enum_by_word()
    {
        SettingsPath.Write(_settings, "walk.avoidAggro", true);
        SettingsPath.Write(_settings, "follow.distance", 4.5);
        SettingsPath.Write(_settings, "loot.listMode", "ExceptListed");

        Assert.True(_settings.Walk.AvoidAggro);
        Assert.Equal(4.5f, _settings.Follow.Distance);
        Assert.Equal(LootListMode.ExceptListed, _settings.Loot.ListMode);
    }

    [Fact]
    public void Write_list_whole_and_by_index()
    {
        SettingsPath.Write(_settings, "loot.itemNames", new JArray("Камень", "Песок"));
        SettingsPath.Write(_settings, "loot.itemNames.1", "Глина");

        Assert.Equal(new List<string> { "Камень", "Глина" }, _settings.Loot.ItemNames);
    }

    [Fact]
    public void Write_index_out_of_list_is_error()
    {
        _settings.Loot.ItemNames = ["Камень"];

        var e = Assert.Throws<SettingsPathException>(() => SettingsPath.Write(_settings, "loot.itemNames.3", "Глина"));

        Assert.Contains("1 шт.", e.Message);
    }

    [Fact]
    public void Write_wrong_value_is_error_and_keeps_old()
    {
        _settings.Walk.AggroMargin = 5;

        Assert.Throws<SettingsPathException>(() => SettingsPath.Write(_settings, "walk.aggroMargin", "много"));
        Assert.Equal(5, _settings.Walk.AggroMargin);
    }

    [Theory]
    [InlineData("chatNotify.token")]
    [InlineData("connection.control")]
    [InlineData("logView.hidden")]
    public void Window_own_parts_are_not_written(string path)
        => Assert.Throws<SettingsPathException>(() => SettingsPath.Write(_settings, path, "x"));

    [Theory]
    [InlineData("")]
    [InlineData("walk..aggroMargin")]
    [InlineData("walk.nope")]
    public void Bad_path_is_error(string path)
        => Assert.Throws<SettingsPathException>(() => SettingsPath.Write(_settings, path, 1));
}

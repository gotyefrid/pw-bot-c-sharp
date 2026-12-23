using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Окно разговора с NPC на «бумажной» памяти: текст и варианты ответа, как их раскладывает клиент 1.4.6.</summary>
public class NpcTalkReaderTests
{
    private const uint BasePointer = 0x009B_3EEC;
    private const uint Dialog = 0x2000_0000, List = 0x2001_0000, Items = 0x2002_0000, Content = 0x2003_0000;
    private static readonly ProfileData Comeback = new ProfileCatalog().Load("comeback146").Data;

    private readonly MemoryImage _memory = new();
    private uint _strings = 0x3000_0000;

    // База → game → менеджеры окон (мир) → окна мира → окно NPC; в окне — список вариантов и текст
    private void Window(string text, params string[] options)
    {
        const uint basePtr = 0x1000_0000, game = 0x1001_0000, managers = 0x1002_0000, gameUi = 0x1003_0000;
        var ui = Comeback.Ui;
        var t = Comeback.NpcTalk;
        _memory.WriteUInt32(BasePointer, basePtr);
        _memory.WriteUInt32(basePtr + Comeback.Base.Game, game);
        _memory.WriteUInt32(game + ui.Managers, managers);
        _memory.WriteUInt32(managers + ui.Active, 1);
        _memory.WriteUInt32(managers + ui.InGame, gameUi);
        _memory.WriteUInt32(gameUi + ui.NpcDialog, Dialog);
        _memory.WriteUInt32(Dialog + t.Options, List);
        _memory.WriteUInt32(Dialog + t.Content, Content);
        _memory.WriteUInt32(Content + Comeback.LoginScreen.ControlText, String(text));
        _memory.WriteUInt32(List + t.ListItems, Items);
        _memory.WriteUInt32(List + t.ListCount, (uint)options.Length);
        _memory.Map(Items, (int)(t.ItemSize * 4));
        for (var i = 0; i < options.Length; i++)
            _memory.WriteUInt32(Items + (uint)i * t.ItemSize, String(options[i]));
    }

    private uint String(string text)
    {
        var at = _strings;
        _memory.WriteBytes(at, Encoding.Unicode.GetBytes(text + "\0"));
        _strings += 0x1000;
        return at;
    }

    private NpcTalk? Read(ProfileData? profile = null)
        => new NpcTalkReader(_memory, new GameRoots(_memory, BasePointer, profile ?? Comeback), profile ?? Comeback).Read();

    [Fact]
    public void Server_message_text_and_its_single_option()
    {
        Window("^ffffffПоздравляем с достижением пятого уровня!", "●Отлично!");

        var talk = Read()!;

        Assert.Equal("Поздравляем с достижением пятого уровня!", talk.Text);
        Assert.Equal(["Отлично!"], talk.Options);
    }

    [Fact]
    public void Options_in_window_order()
    {
        Window("Чем могу помочь?", "●Задания", "●Лавка", "●Назад");

        Assert.Equal(["Задания", "Лавка", "Назад"], Read()!.Options);
    }

    [Fact]
    public void Empty_list_is_no_options()
    {
        Window("Прощай.");

        var talk = Read()!;

        Assert.Equal("Прощай.", talk.Text);
        Assert.Empty(talk.Options);
    }

    [Fact]
    public void Not_read_where_profile_has_no_offsets()
    {
        // Окно есть, но в профиле нет смещений текста/вариантов — не читаем
        Window("Текст", "●Вариант");
        var json = new ProfileCatalog().ReadJson("comeback146");
        var unknown = ProfileJson.Parse(json.Replace(
            "\"npcTalk\": { \"options\": \"0x24C\", \"content\": \"0x250\", \"listItems\": \"0x168\", \"listCount\": \"0x174\", \"itemSize\": \"0x808\" }",
            "\"npcTalk\": { \"options\": \"\", \"content\": \"\", \"listItems\": \"\", \"listCount\": \"\", \"itemSize\": \"\" }"));

        Assert.Null(Read(unknown));
    }

    [Fact]
    public void Not_read_outside_world()
    {
        Window("Текст", "●Вариант");
        _memory.WriteUInt32(0x1002_0000 + Comeback.Ui.Active, 0);

        Assert.Null(Read());
    }
}

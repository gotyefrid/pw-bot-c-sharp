using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Notes.Core.Calls;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.World;

namespace Notes.Tests.Fakes;

/// <summary>
/// «Клиент игры» в процессе самих тестов: перс рядом с учителем скиллов, справочник игры, описания скиллов — разложены в памяти по
/// смещениям профиля сервера, а функции игры («привет», отправка пакета, закрыть окно) отвечают как сервер. Подключение
/// (<see cref="Connection"/>), снимки, мозг и вызовы — настоящие.
/// </summary>
internal sealed class TeacherClient : IDisposable
{
    private const int Size = 0x80000;
    private const uint TeacherWid = 0x80001234, Service = 11535, HostWid = 0x1234;
    public const int Class = 3, First = 101, Second = 102, NotTaught = 103;
    private const int Price = 50, SpiritCost = 20;

    [UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.ThisCall)]
    private delegate void OneArg(uint self, uint arg);

    [UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.ThisCall)]
    private delegate void TwoArgs(uint self, uint a, uint b);

    [UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.ThisCall)]
    private delegate void ThreeArgs(uint self, uint a, uint b, uint c);

    private readonly IntPtr _memory;
    private readonly ProfileData _data;
    private readonly GameProcess _self;
    private readonly uint _host, _npc, _dialog, _skills;
    private readonly List<Delegate> _alive = [];
    private readonly Dictionary<int, uint> _stubs = [];
    private readonly List<string> _asked = [];
    private uint _free;
    private int _known;

    public TeacherClient(string server, int teacherTid, string name = "Тестовый")
    {
        _data = new ProfileCatalog().Load(server).Data;
        // Таблицы заданий в памяти теста нет — как на сервере без неё: иначе бот заданий ждал бы, пока игра её загрузит
        _data.Quests.GetType().GetProperty(nameof(_data.Quests.Table))!.SetValue(_data.Quests, 0u);
        _memory = VirtualAlloc(IntPtr.Zero, new IntPtr(Size), 0x3000, 0x40);
        _free = unchecked((uint)_memory.ToInt32());
        var (h, e, t, n) = (_data.Host, _data.ElementData, _data.Teacher, _data.Npc);

        var pointer = Take(4);
        var root = Take(0x1000);
        var game = Take(0x1000);
        _host = Take(0x3000);
        Put(pointer, root);
        Put(root + _data.Base.Game, game);
        Put(root + _data.Base.Session, Take(0x100));
        Put(game + h.Struct, _host);

        // Окно NPC
        var (managers, inGame) = (Take(0x100), Take(0x2000));
        _dialog = Take(0x1000);
        Put(game + _data.Ui.Managers, managers);
        Put(managers + _data.Ui.Active, 1);
        Put(managers + _data.Ui.InGame, inGame);
        Put(inGame + _data.Ui.NpcDialog, _dialog);

        // Перс: 10 уровень, скиллов нет
        Put(_host + h.Wid, HostWid);
        Put(_host + h.NamePointer, Text(name));
        Put(_host + h.Level, 10);
        foreach (var hp in new[] { h.Hp, h.MaxHp, h.Mp, h.MaxMp })
            Put(_host + hp, 1000);
        Put(_host + h.Class, Class);
        Put(_host + h.Money, 1_000_000);
        Put(_host + h.Spirit, 1000);
        Put(_host + h.ReviveOffer, BitConverter.ToUInt32(BitConverter.GetBytes(-1f), 0));
        _skills = Take(0x100);
        Put(_host + h.Skills, _skills);

        // Учитель в списке NPC мира
        var w = _data.World;
        var (world, manager, slots, node, npc, record) = (Take(0x1000), Take(0x100), Take(w.SlotCount * 4), Take(0x10), Take(0x1000), Take(0x1000));
        Put(game + w.World, world);
        Put(world + w.Npcs.Manager, manager);
        Put(manager + w.Npcs.SlotArray, slots);
        Put(manager + w.Npcs.Count, 1);
        Put(slots, node);
        Put(node + w.ObjectInSlot, npc);
        Put(npc + n.Wid, TeacherWid);
        Put(npc + n.Tid, (uint)teacherTid);
        Put(npc + n.Type, (uint)NpcKind.Npc);
        Put(npc + n.NamePointer, Text("Наставник"));
        Put(npc + n.Essence, record);
        _npc = npc;

        // Справочник: запись учителя и его услуга «учит скиллам»
        const uint npcKind = 0x3A;
        var (elements, buckets, records, sizes, npcNode, serviceNode, service) =
            (Take(0x2000), Take(4), Take(0x400), Take(0x400), Take(0x20), Take(0x20), Take(0x1000));
        Put(root + e.Manager, elements);
        Put(elements + e.Table + e.BucketCount, 1);
        Put(elements + e.Table + e.Buckets, buckets);
        Put(elements + e.Records, records);
        Put(elements + e.RecordSizes, sizes);
        Put(buckets, npcNode);
        Put(npcNode, serviceNode);
        foreach (var (at, key, kind, address) in new[] { (npcNode, (uint)teacherTid, npcKind, record), (serviceNode, Service, t.ServiceKind, service) })
        {
            Put(at + e.NodeKey, key);
            Put(at + e.NodeKind, kind);
            Put(records + kind * 4, address);
            Put(sizes + kind * 4, 0x1000);
        }
        Bytes(record + _data.Inventory.PlainName, Encoding.Unicode.GetBytes("Наставник"));
        Put(record + t.NpcService, Service);
        // Второй скилл — раньше первого: что учить раньше, решают требования, а не порядок списка
        Put(service + t.Skills, Second);
        Put(service + t.Skills + 4, First);

        Stub(First, 0);
        Stub(Second, First);
        Stub(NotTaught, 0);

        var functions = new Dictionary<string, GameFunction>(_data.Functions)
        {
            [GameFunctions.NpcHello] = Function(GameFunctions.NpcHello, new OneArg((_, wid) => Hello(wid))),
            [GameFunctions.NpcDialogClose] = Function(GameFunctions.NpcDialogClose, new OneArg((_, _) => Shown(false))),
            [GameFunctions.SendPacket] = Function(GameFunctions.SendPacket, _data.Functions[GameFunctions.SendPacket].Args.Count == 2
                ? new TwoArgs((_, a, b) => Packet(a, b))
                : new ThreeArgs((_, a, b, c) => Packet(a, b, c))),
        };
        _data.Functions.Clear();
        foreach (var f in functions.Where(f => f.Key is GameFunctions.NpcHello or GameFunctions.NpcDialogClose or GameFunctions.SendPacket))
            _data.Functions[f.Key] = f.Value;

        Log = new RingBufferSink();
        using var self = Process.GetCurrentProcess();
        var icons = new SkillIcons(_stubs.ToDictionary(s => s.Key, _ => ""), [], IconAtlas.Empty, null, _stubs);
        Connection = ClientConnection.Open(self.Id, _data, new Logger { MinLevel = LogLevel.Debug }.AddSink(Log),
            new GameRoots(_self = GameProcess.Open(self.Id), pointer, _data), icons);
    }

    public ClientConnection Connection { get; }

    public RingBufferSink Log { get; }

    /// <summary>Что бот просил у «сервера», по порядку: «привет», «учить 101», «закрыть».</summary>
    public IReadOnlyList<string> Asked
    {
        get
        {
            lock (_asked)
                return _asked.ToList();
        }
    }

    /// <summary>Поставить учителя в <paramref name="teacher"/>, перса — рядом.</summary>
    public void Place(Position teacher)
    {
        At(_npc + _data.Npc.Location, teacher);
        At(_host + _data.Host.Location, teacher with { X = teacher.X + 2 });
    }

    // «Сервер»: разговор начат — игра помнит собеседника и показывает окно
    private void Hello(uint wid)
    {
        Say("привет");
        if (wid != TeacherWid)
            return;
        Put(_host + _data.Host.TalkNpc, wid);
        Shown(true);
    }

    private void Shown(bool shown)
    {
        if (!shown)
            Say("закрыть");
        Put(_dialog + _data.LoginScreen.DialogShown, shown ? 1u : 0);
    }

    // Просьба «выучить»: [0x25:2][услуга:4][длина:4][скилл:4]; предыдущий не выучен — «сервер» молча отказывает
    private void Packet(params uint[] args)
    {
        var data = args[_data.Functions[GameFunctions.SendPacket].Args.ToList().IndexOf("data")];
        var skill = Get(data + 10);
        if ((Get(data) & 0xFFFF) != 0x25 || Get(data + 2) != _data.Packets.LearnSkillService)
            return;
        Say($"учить {skill}");
        if (Get(_host + _data.Host.TalkNpc) != TeacherWid || skill == Second && _known == 0)
            return;
        var learned = Take(0x40);
        Put(learned + _data.Skill.Id, skill);
        Put(learned + _data.Skill.Level, 1);
        Put(_skills + (uint)_known * 4, learned);
        Put(_host + _data.Host.Money, Get(_host + _data.Host.Money) - Price);
        Put(_host + _data.Host.Spirit, Get(_host + _data.Host.Spirit) - SpiritCost);
        Put(_host + _data.Host.SkillsCount, (uint)++_known);
    }

    private void Say(string what)
    {
        lock (_asked)
            _asked.Add(what);
    }

    // Описание скилла: одноуровневый, с 10 уровня, за дух и деньги
    private void Stub(int id, int previous)
    {
        var o = _data.Skill.Learn;
        var (stub, methods) = (Take(0x80), Take(0x100));
        _stubs[id] = stub;
        Put(stub, methods);
        Put(stub + 4, (uint)id);
        Put(stub + o.Class, Class);
        Put(stub + o.MaxLevel, 1);
        foreach (var (slot, value) in new[] { (o.Level, 10), (o.Spirit, SpiritCost), (o.Money, Price), (o.Book, 0) })
        {
            // mov eax, число; ret 4
            var code = Take(16);
            Bytes(code, [0xB8, .. BitConverter.GetBytes(value), 0xC2, 0x04, 0x00]);
            Put(methods + slot, code);
        }
        if (previous == 0)
            return;
        var pairs = Take(8);
        Put(pairs, (uint)previous);
        Put(pairs + 4, 1);
        Put(stub + o.Previous, pairs);
        Put(stub + o.Previous + 4, pairs + 8);
    }

    // На месте функции игры — «jmp на наш код»; как звать (this, аргументы) — из профиля сервера
    private GameFunction Function(string name, Delegate code)
    {
        _alive.Add(code);
        var real = _data.Functions[name];
        var at = Take(16);
        byte[] jump = [0xE9, .. BitConverter.GetBytes(unchecked(Marshal.GetFunctionPointerForDelegate(code).ToInt32() - (int)at - 5)), 0xCC, 0xCC, 0xCC];
        Bytes(at, jump);
        using var self = Process.GetCurrentProcess();
        return new GameFunction
        {
            Rva = unchecked(at - (uint)self.MainModule!.BaseAddress.ToInt32()), Convention = real.Convention, This = real.This, Args = real.Args,
            Signature = Signature.Parse(string.Join(" ", jump.Select(b => b.ToString("X2")))),
        };
    }

    private uint Take(int size)
    {
        var at = _free;
        _free += (uint)(size + 15) & ~15u;
        if (_free - unchecked((uint)_memory.ToInt32()) > Size)
            throw new InvalidOperationException("память теста кончилась");
        return at;
    }

    private uint Text(string text)
    {
        var at = Take(text.Length * 2 + 2);
        Bytes(at, Encoding.Unicode.GetBytes(text));
        return at;
    }

    private void At(uint at, Position p)
    {
        Bytes(at, BitConverter.GetBytes(p.X));
        Bytes(at + 4, BitConverter.GetBytes(p.Height));
        Bytes(at + 8, BitConverter.GetBytes(p.Y));
    }

    private static uint Get(uint at) => unchecked((uint)Marshal.ReadInt32(new IntPtr(unchecked((int)at))));
    private static void Put(uint at, uint value) => Marshal.WriteInt32(new IntPtr(unchecked((int)at)), unchecked((int)value));
    private static void Bytes(uint at, byte[] bytes) => Marshal.Copy(bytes, 0, new IntPtr(unchecked((int)at)), bytes.Length);

    public void Dispose()
    {
        Connection.StopBotAsync().Wait(ClientConnection.StopWait);
        Connection.Dispose();
        _self.Dispose();
        VirtualFree(_memory, IntPtr.Zero, 0x8000);
        GC.KeepAlive(_alive);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr address, IntPtr size, uint type, uint protect);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualFree(IntPtr address, IntPtr size, uint type);
}
